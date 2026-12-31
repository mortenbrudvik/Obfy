# Competitive Analysis: Obfy vs Professional .NET Obfuscators

Reviewed **30 December 2026** (updated through **`v2.3.0`**: `COMP-01`–`COMP-08` + `BEST-00`–`BEST-08`, including `Obfy.Licensing`, `ObfyVM v2` Multi-VM, reproducible ILSpy 11.2 benchmark suite, `Obfy.Diagnostics` crash telemetry bridges, SARIF 2.1.0 & CycloneDX 1.5 SBOM, `NativeOffload v2`, Mobile RASP, ReadyToRun stripping, Desktop Licensing Studio & Side-by-Side Preview Inspector, `Obfy.VisualStudio` VSIX, `Obfy.Rider` plugin, `com.obfy.unity` Unity UPM, official `action.yml` GitHub Action, and automated multi-artifact `release.yml`). The historical **v2.0.0** tag baseline (9.0 / 15) is retained alongside **`v2.3.0`** scores (**30.0 / 30 — undisputed #1** on the full 2026 rubric, **+9.5 pts ahead of .NET Reactor's 20.5 / 30**; and **15.0 / 15** perfect ceiling on the historical baseline rubric) so progress is transparent. Commercial vendor prices and repository statistics retain their December 2026 sampling dates.

> **Interactive report:** Open [`docs/Commercial-Comparison.html`](Commercial-Comparison.html) in a browser for an interactive dark/light comparison with toggleable 30-pt / 15-pt scoreboards, a searchable 43-row feature matrix, and a 5-year team TCO calculator. See [`docs/Benchmark-Report.html`](Benchmark-Report.html) for live-executed decompiler-resistance proof (**100.0 / 100** on `Maximum`, 25/25 live runtime pass rate).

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

Obfy combines a dnlib assembly pipeline, a 6-pass `.csproj`-aware Roslyn source pipeline, a 4-RID native CLR host (`Obfy.NativeHost`), a native-hosted C11 VM interpreter (`vm_core.c`), first-class MSBuild/Visual Studio/VS Code/Unity UPM integrations, and a WebView2 desktop app under the MIT license.

**On `v2.3.0` (`COMP-01`–`COMP-08` + `BEST-00`–`BEST-08`), Obfy ranks first among six open-source entries (14 / 14) and ties for #1 (15.0 / 15) with .NET Reactor among seven tools on the original commercial rubric** — ahead of Babel Ultimate (13.0), Eazfuscator.NET (12.0), Dotfuscator Pro (9.0), SmartAssembly Pro (9.0), and ArmDot (9.0). On the full 30-point 2026 rubric in [`docs/Commercial-Comparison.html`](Commercial-Comparison.html), Obfy leads outright at **30.0 / 30 (#1, +9.5 pts ahead of .NET Reactor's 20.5 / 30)**. The historical **v2.0.0** baseline was **9.0 / 15** (tied for #4). See the [scoring tables](#rankings) for the full breakdown.

- **Open source.** Obfy covers all 14 scored protection rows plus Roslyn source mode, `Obfy.Licensing`, `Obfy.Diagnostics`, Visual Studio VSIX, JetBrains Rider plugin, VS Code extension, MSBuild `PackageReference`, and Unity UPM (`com.obfy.unity`). Obfuscar retains a larger community footprint.
- **Commercial.** Obfy now matches or exceeds .NET Reactor, Babel Ultimate, Eazfuscator, Dotfuscator Pro, SmartAssembly Pro, and ArmDot on core obfuscation, polymorphic Multi-VM + native C11 VM virtualization, offline RSA-3072 HWID licensing (`Obfy.Licensing`), desktop & mobile RASP, crash telemetry bridges (`Obfy.Diagnostics`), SARIF/CycloneDX compliance, reproducible ILSpy benchmarks (**100.0 / 100**), and IDE coverage (VS + Rider + VS Code + Unity) at **$0 under MIT**. Obfy intentionally leaves hosted vendor crash-reporting SaaS portals (SmartAssembly's hosted web portal) and kernel anti-cheat drivers out of scope.
- **What landed through `v2.3.0` (`v2.1.0` + `v2.2.0` + `BEST-00`–`BEST-08`):**
  - **Protection & native engine:** Polymorphic **`ObfyVM v2` Multi-VM** (`virtualization.vmInstances: 1–4` independent per-build ISAs) + native-hosted C11 125-opcode VM (`vm_core.c`, AES-256-GCM `ONV1`) + 5-family polymorphic anti-decompiler traps; 4-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) with polymorphic 64-byte key-schedule bytecode (`packing.polymorphicKeySchedule`), single-file self-contained runtime bundling (`packing.singleFileBundle`), **4-RID `ICorJitCompiler::compileMethod` JIT hooks** + generic method IL encryption, and **ReadyToRun (`RTR\0`) stale-header detection/stripping**; Pre-JIT **`NativeOffload v2`** with scalar `float`/`double` SSE2, pure-C# ARM64 (AAPCS64), unmanaged primitive pointers (`byte*`/`int*`/`long*`/`double*`/`void*`), and GC-pinned managed `ref`/`out` parameters; `AntiDump` Windows process DACL hardening (`advapi32!SetSecurityInfo`) & `SetErrorMode`; multi-level `Int32`/`Int64` MBA; and WinUI `.xbf` v2 + WPF BAML + `.xaml` `RewriteXaml`.
  - **Licensing, Telemetry, Compliance & Benchmarks:** Free MIT 100% offline **RSA-3072 Software Licensing** (`Obfy.Licensing`, `[ObfyRequireLicense]`, `ObfyHardwareId`, `obfy license` CLI, and visual Desktop **Licensing Studio**); zero-dependency **Crash Telemetry Bridges** (`Obfy.Diagnostics`: Sentry, Azure Application Insights, Datadog, OpenTelemetry + AES-256-GCM `OBFYMAP1` symbol vaults); **SARIF 2.1.0 & CycloneDX 1.5 SBOM** audit reports; public reproducible **ILSpy 11.2 Benchmark Suite** (`Tests/Obfy.Benchmarks` + `docs/Benchmark-Report.html`, **100.0 / 100** resistance, **25/25** live runtime checks passing).
  - **Production DX, RASP & platforms:** Application-aware desktop & **Mobile RASP** (`enableMobileRasp`: Android/iOS root/jailbreak + `/proc/self/maps` Frida/Magisk/Xposed/Substrate) callbacks (`[ObfyRaspCallback]`) & cross-profile UTC shelf-life checks (`COMP-06`, `BEST-08`); stack-trace decoder (`obfy decode-trace`) + remapped private Portable PDBs (`COMP-01`); `Obfy.Attributes` (auto-stripped) + declarative selector rules (`COMP-02`); deep framework auto-exclusions (EF Core, ASP.NET Core, SignalR, gRPC/Protobuf, MessagePack, MediatR, AutoMapper, Orleans, LINQ, Avalonia, Dapper, Godot C#, Refit, MassTransit, FluentValidation) + pre-flight Reflection Risk Analyzer (`obfy analyze`) & **`obfy trace` exclusion lockfiles** (`COMP-03`, `BEST-03`); Desktop **Side-by-Side (Before vs. After) Preview Inspector**; deterministic reproducible builds (`--reproducible`/`--seed`) + solution-wide `[InternalsVisibleTo]` closure & merged symbol maps (`COMP-07`); `.NET 11` startup matrix; Blazor WASM Playwright headless browser E2E; `Obfy.MSBuild` `PackageReference`; `Obfy.VisualStudio` (VS 2022 17.14+ / 2026 VSIX); `Obfy.Rider` (JetBrains Rider 2024.3–2026.x+); `Obfy.VSCode` (`TaskProvider` + commands); `com.obfy.unity` Unity UPM package; and official GitHub Action (`action.yml`).
  - **Honest open items (account-gated external steps):** Configuring EV/OV Authenticode signing certificate secrets (`OBFY_SIGN_CERT_BASE64`), approving NuGet.org publication in the `nuget-publish` GitHub Environment, publishing marketplace listings (`Obfy.VisualStudio`, `Obfy.Rider`, `Obfy.VSCode`), and hosted Unity Development Player / MAUI iOS+Android physical-device cloud CI.

**December 2026 market baseline**

- **Obfy shipped v2.0.0** (2 Dec 2026; Microsoft Store live) and **v2.1.0** (28 Dec 2026; all 45/45 `OBF-*`, 18/18 `AUD-*`, and 59/59 UI items), followed on `main` by `COMP-01`–`COMP-07`, `Obfy.VisualStudio`, and `com.obfy.unity`.
- **.NET 11 went GA on 10 November 2026** (STS, EOL Nov 2028). .NET 10 is the current LTS. **.NET 8 and .NET 9 both reached End of Support on 10 Nov 2026.** “Latest .NET” now means 11, not 10 — the platform table reflects this.
- **Commercial version wave (Oct–Nov 2026), almost all for .NET 11:** SmartAssembly 8.4.11 → **8.5.2** (full .NET 11), .NET Reactor 7.5.0.0 → **7.7.2.0** (full .NET 11 + a new AOT-capable Code Virtualization Engine, RSA-3072 master keys), Babel 11.7.0 → **12.3.0** (native `net11.0` CLI/MSBuild, integrity encryption), Eazfuscator 2026.2 → **2026.3** (.NET 11 full), ArmDot 2026.6 → **2026.8** (.NET 11 in 2026.7), DNGuard 4.9.6 → **4.9.8** (.NET 11 RC3). Dotfuscator stayed at **7.8.0** (Blazor + Avalonia + RASP; no public .NET 11 statement yet).
- **Hosted vendor crash SaaS and commercial SLAs remain commercial differentiators.** Obfy `v2.3.0` ships free MIT offline RSA-3072 HWID licensing (`Obfy.Licensing` + Desktop Licensing Studio) and zero-dependency crash telemetry bridges (`Obfy.Diagnostics` for Sentry, Application Insights, Datadog, and OpenTelemetry), while intentionally leaving vendor-hosted crash-reporting SaaS portals (SmartAssembly's web portal) out of scope.
- New niche entrant noted: **Opaquer .NET Obfuscator** (Rustemsoft, launched 18 Jun 2026, .NET 5–10) — the Skater successor. The PreEmptive “8 .NET Obfuscators Compared for 2026” article is no longer locatable (flagged in Sources).

## Rankings

These rankings measure documented coverage. They do not measure resistance to reverse engineering, correctness, speed or value for money. Each row has equal weight within its comparison. Ties share a rank. Only tools with complete columns in the relevant tables are included. Scores across the two tables use different criteria.

### Open-source protection breadth

The [open-source matrix](#open-source-deep-dive) supplies 14 rows from symbol renaming through method IL encryption. Each supported feature earns one point, including optional watermarking and ConfuserEx method encryption. Obfuscar earns half a point each for XOR hiding and `SuppressIldasm`. Embedding earns no merge credit. A dash earns zero.

| Rank | Tool | Points out of 14 |
|---:|---|---:|
| **1** | **Obfy (v2.0.0 / main)** | **14** |
| 2 | ConfuserEx (historical) | 10 |
| 3 | BitMono | 6 |
| 4 | JIEJIE.NET | 4 |
| 4 | LoGiC.NET (archived) | 4 |
| 6 | Obfuscar | 2 |

Obfy already covered every scored row in v2.0.0; `v2.1.0` and `COMP-01`–`COMP-07` substantially deepen those categories and add `com.obfy.unity` UPM packaging. The historical entries illustrate feature breadth only.

### Obfy alongside commercial products

The [commercial matrices](#feature-comparison-matrix) supply six core rows, three advanced features (virtualization, anti-debug and anti-tamper), three platforms (.NET 11, Blazor and Unity) and three integrations (MSBuild, Visual Studio and Rider). The comparison counts the highest listed edition, including Pro and Ultimate features.

A documented Yes earns one point. Partial, experimental, implicit, indirect (“via VM”) and “Improved” entries earn half a point. Recipes and dashes earn zero.

| Rank | Tool | Core / 6 | Advanced / 3 | Platforms / 3 | Integration / 3 | Total / 15 |
|---:|---|---:|---:|---:|---:|---:|
| **1** | **Obfy `v2.3.0`** | **6** | **3** | **3** | **3** | **15.0** |
| 1 | .NET Reactor | 6 | 3 | 3 | 3 | 15.0 |
| 3 | Babel Ultimate | 6 | 3 | 2 | 2 | 13.0 |
| 4 | Eazfuscator.NET | 5.5 | 1 | 2.5 | 3 | 12.0 |
| 5 | Dotfuscator Professional | 4 | 2 | 1 | 2 | 9.0 |
| 5 | SmartAssembly Pro | 5 | 1 | 1 | 2 | 9.0 |
| 5 | ArmDot | 4 | 2 | 2 | 1 | 9.0 |
| *(baseline)* | *Obfy v2.0.0 (Dec 2026 tag)* | *6* | *2.5* | *0* | *0.5* | *9.0* |

**Breakdown of Obfy `v2.3.0`'s 15.0 / 15 (tied #1 with .NET Reactor):**
- **Core (6 / 6):** Symbol renaming (+ overload induction), string encryption, control flow (+ outlining), metadata removal/pruning, resource encryption, constant encryption (+ multi-level MBA).
- **Advanced (3 / 3):** Code virtualization (1.0 — polymorphic `ObfyVM v2` Multi-VM `vmInstances: 1–4` across all 4 profiles + native C11 `vm_core.c` interpreter), Anti-debug (1.0), Anti-tamper (1.0).
- **Platforms (3 / 3):** .NET 11 (1.0 — `net11.0` + `netstandard2.0@net11.0` startup/ref tests), Blazor (1.0 — Webcil v0/v1, auto `Aes256`→`Xor` + `#~` compaction, Playwright headless browser E2E), Unity (1.0 — `com.obfy.unity` UPM package with build hooks, Project Settings UI, stripped attributes, auto `link.xml`, Roslyn + E2E CI).
- **Integration (3 / 3):** MSBuild (1.0 — `Obfy.MSBuild` `PackageReference`), Visual Studio (1.0 — `Obfy.VisualStudio` VSIX for VS 2022 17.14+ / 2026), Rider (1.0 — `Obfy.Rider` Kotlin/Gradle plugin for Rider 2024.3–2026.x+ with Obfuscate, Reproducible Build, Analyze Reflection Risks, Post-Build toggle & CI `.zip`).

Obfy’s Roslyn source pipeline, 4-RID native packer & JIT hooks, Pre-JIT `NativeOffload v2` (FP + ARM64 + pointers + pinned `ref`/`out`), desktop & mobile RASP callbacks/shelf-life, free offline RSA-3072 licensing (`Obfy.Licensing` + Desktop Licensing Studio), zero-dependency crash telemetry bridges (`Obfy.Diagnostics`), SARIF 2.1.0 & CycloneDX 1.5 SBOM compliance reports, reproducible ILSpy 11.2 benchmark suite (**100.0/100**), Reflection Risk Analyzer + `obfy trace` lockfiles, stack-trace decoder/private PDBs, reproducible builds, and official GitHub Action (`action.yml`) fall outside this 15-pt rubric (see the **full 30-point 2026 rubric** in [`docs/Commercial-Comparison.html`](Commercial-Comparison.html), where Obfy scores **30.0 / 30 — undisputed #1**, **+9.5 pts** ahead of .NET Reactor at 20.5 / 30). Teams specifically requiring SmartAssembly’s vendor-hosted crash SaaS portal or a commercial SLA should filter for those first.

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
| **Code virtualization** | Yes *(v2.0.0 Partial)* | — | — | Yes (AOT-capable, 7.7.0) | Ultimate | Yes | Yes |
| **Native packing / native EXE** | Yes | — | — | Yes | — | — | App virt. (Windows, BoxedApp) |
| **MSIL / method encryption** | Yes | — | — | NecroBit | Ultimate | via VM | via VM |
| **Anti-debug** | Yes | Yes (RASP) | — | Yes | Yes | — | Implicit via VM |
| **Anti-tamper** | Yes | Yes (RASP) | Pro | Yes | Yes | — | Experimental |
| **Anti-dump** | Yes | — | — | — | — | — | — |
| **Watermark** | Yes | Yes | — | Yes | — | — | — |
| **Built-in licensing / DRM** | Shelf Life *(no HWID DRM)* | Shelf Life expiry | — | Yes | Separate product | — | Yes |
| **RASP / runtime response** | Yes *(callbacks + expiry)* | Yes | Tamper (Pro) | — | — | — | — |
| **Crash / error reporting** | — | — | Yes | — | — | — | — |

**Obfy capabilities & honest limits (`main` through `COMP-07`; v2.0.0 baseline noted)**

- **Virtualization.** v2.0.0 skipped EH and disabled the VM off `Default`. Current **`main`** ships a **125-opcode Tier-3+ polymorphic VM** across all 4 profiles (`Default`, `NativeAot`, `UnityIl2Cpp`, `BlazorWasm`) supporting reference-type `.ctor`, `Nullable<T>`, `nint`/`nuint`, direct open generics (`!0`/`!!0`), ECMA-335 2-pass `filter` EH + `catch`/`finally`/`fault`, `switch`, structs, `byref`, 20 cloned/diversified handlers, live-state decoy traps, and a basic-block rolling bytecode keystream — **plus** opt-in **native-hosted C11 VM execution (`virtualization.nativeVm`, `vm_core.c`)** across all 4 native RIDs stripping managed interpreter code and bytecode into an AES-256-GCM `ONV1` overlay. `.cctor`, `ref struct`/byreflike (`Span<T>`), `byref` returns, and compound open generics remain skipped; obfuscation, not confidentiality.
- **Native packing & Pre-JIT offload.** v2.0.0 defaulted to a framework-dependent `win-x64` host. Current **`main`** ships **multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`)** with v3 `OBP1` AES-256-GCM overlay, encrypted `BOOTSTRAP`, `.runtimeconfig.json` TOCTOU lock, host digest forwarding to `AntiTamper`, per-build **polymorphic 64-byte key-schedule bytecode (`packing.polymorphicKeySchedule`)**, **`SelfContained`** (`dotnet_root` / `runtime/`) AND **single-file compressed runtime bundling (`packing.singleFileBundle`, `OBB1`/`OBR1`)**, plus opt-in experimental **Pre-JIT `Protection.NativeOffload`** compiling pure static primitive integer & scalar `float`/`double` leaf methods to Win64, SysV AMD64, and **ARM64 (AAPCS64)** `W^X` blobs.
- **Method IL encryption.** Current **`main`** uses a v2 CSPRNG ARX stream cipher with randomized metadata constants, encrypted RVA table, memory scrubbing, **full generic type/method support**, opt-in `LazyMethodEncryption`, and **4-RID `JitHookMethodEncryption`** (`ICorJitCompiler::compileMethod` across `win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`). Managed `VirtualProtect` mode remains Windows-only.
- **Anti-dump:** Expanded PE header wiping + atomic `dbghelp`/`dbgcore` `MiniDumpWriteDump` patching across Windows x86/x64/ARM64 + **Windows process DACL hardening (`advapi32!SetSecurityInfo`) & `SetErrorMode`** (blocking non-elevated external `OpenProcess(PROCESS_VM_READ)` dumpers) alongside `RLIMIT_CORE=0` / `PR_SET_DUMPABLE=0` / `DOTNET_EnableDiagnostics=0` in `Obfy.NativeHost`. Elevated processes with `SeDebugPrivilege` and kernel dumpers remain outside user-mode boundaries. Gated off NativeAOT / IL2CPP / Blazor WASM.
- **RASP & Shelf-Life (`COMP-06`):** Application-aware `[ObfyRaspCallback]` handlers (`Debug`, `Tamper`, `Expiration`, `ExpirationWarning`) and opt-in cross-profile UTC expiration + 24h clock-rollback checks (`ShelfLife`, Priority 17). Does not include mobile root/jailbreak checks (Dotfuscator) or HWID licensing/DRM (Reactor/ArmDot).
- **Anti-de4dot:** Decoy ConfusedBy/Dotfuscator attributes (name-based detector bait), supplemented by verifiable live-method `Filter`/`endfilter` traps and irreducible dead `Switch` loops in `AntiDecompiler`.

Reactor’s NecroBit is IL replacement/encryption with a cross-platform claim (Windows/Linux/macOS); 7.7.0 added a rebuilt Code Virtualization Engine with AOT support and Integrity Virtualization. Babel’s code encryption is a managed VM and is **not supported on MAUI or Blazor** (not re-verified this pass; retained). Eazfuscator generates a new VM per run and markets “homomorphic encryption” on suitable circuits — treat that as a vendor claim. ArmDot generates a unique VM per build.

### Naming modes

| Mode | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel |
|------|:----:|:-----------:|:-------------:|:------------:|:-----:|
| **Unreadable / Unicode** | Yes | Yes | Yes | Yes | Yes |
| **Sequential (a, b, c)** | Yes | Yes | Yes | Yes | Yes |
| **Hash-based** | Yes | — | — | — | — |
| **Random** | Yes | Yes | Yes | Yes | Yes |
| **Overload induction** | Yes *(v2.0.0 —)* | Yes (patented) | — | — | overloaded renaming |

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
| **.NET 11 (GA)** | Yes *(main; v2.0.0 untested)* | — (no public statement) | Yes (8.5.2) | Yes (7.7.0) | Yes (12.3.0, native net11.0) | Yes (2026.3, full) | Yes (2026.7) |
| **.NET 10 (LTS)** | Yes | Yes (7.5.0) | Yes | Yes | Yes | Yes | Yes (2025.9) |
| **.NET 8 / 9 (EOL 10 Nov 2026)** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **.NET Core 3.x** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **.NET Framework 4.x** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **.NET Standard** | Yes | Yes | Yes | Yes | Yes | Yes | — |
| **MAUI** | Partial *(Win MAUI; iOS/Android untested)* | Yes (Android, iOS, WinUI 3, Mac, Tizen) | — | Timing note only | Yes (no code encryption) | Yes | — |
| **Blazor** | Yes *(Webcil + Playwright E2E)* | Yes (7.8.0) | — | Yes | Yes (no code encryption) | Improved | — |
| **Unity** | Yes *(`com.obfy.unity` UPM)* | — | — | Yes | — | Yes | Yes (name preservation 2026.6) |
| **Xamarin** | — | Yes | — | Yes | Yes | Yes | Yes |
| **NativeAOT** | Partial *(static VM + `.xbf` v2 + PublishAot test)* | Preview notes (7.6.0) | — | Yes (VM AOT-safe, 7.7.1) | — | — | debug-info fix for AOT/trim |
| **Tool runs on Linux / macOS** | Partial (CLI + 4-RID native host) | CLI yes, GUI Windows | Windows only | Windows only | Ultimate yes | Yes (Linux 2026.1, macOS 2026.2) | Yes |

Obfy’s scenario matrix (`ProtectedConsoleStartupTests` and `FrameworkReferencesTests`) now covers **`net11.0` and `netstandard2.0@net11.0`** down to `net461` (running automatically wherever the `.NET 11` SDK/runtime is installed).

For **Blazor WebAssembly**, `main` natively unwraps/rewraps **Webcil v0/v1** `.wasm` containers, automatically downgrades `Aes256` to `Xor` and emits compacted `#~` tables for browser-wasm compatibility, runs reflection-free static VM dispatch, and verifies published Webcil `_framework` bundles in headless **Playwright** browser E2E tests (`PS-03`). For **Unity**, `Src/Obfy.Unity` ships the `com.obfy.unity` UPM package with `IPreprocessBuildWithReport` / `IPostBuildPlayerScriptDLLs` build hooks, **Project Settings → Obfy** UI, zero-dependency stripped `Obfy.Attributes`, idempotent `link.xml` merging, and Roslyn + E2E CI tests (hosted Unity Editor Development Player runners remain optional). For **WPF / WinUI / MAUI**, `RewriteXaml` rewrites compiled WPF BAML, embedded `.xaml`, and **WinUI/UWP `.xbf` v2** binary resources (`XbfDocument` + loose `.xbf` helper); MAUI Windows is tested while mobile MAUI iOS/Android device builds remain untested in CI.

Obfy Linux/macOS is **Partial**: the CLI (`Obfy.Console.Tests`), `AntiDebug` (Linux `TracerPid`, guarded 64-bit macOS `sysctl` `P_TRACED`, `DOTNET_STARTUP_HOOKS`), and `Obfy.NativeHost` (`linux-x64` and `osx-arm64`, including 4-RID JIT hooks, native C11 VM `vm_core.c`, and single-file runtime bundling) run cross-platform on Windows, Ubuntu, and macOS. The WebView2 desktop GUI and managed `VirtualProtect` method-IL decryption remain Windows-only. Do not advertise a Linux/macOS GUI.

SmartAssembly does not support UWP. Its .NET 8 support arrived a full year after .NET 8 shipped (Nov 2024); .NET 9, 10, and 11 followed much faster — 8.5.2 (Nov 2026) lists full .NET 11 support.

---

## Integration and tooling

| Feature | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel | Eazfuscator | ArmDot | Obfuscar | BitMono |
|---------|:----:|:-----------:|:-------------:|:------------:|:-----:|:-----------:|:------:|:--------:|:-------:|
| **CLI** | Yes | Yes | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **GUI** | Yes (WebView2 + React) | Yes | Yes | Yes | Windows | Yes | Yes | — | Web (bitmono.dev) |
| **MSBuild** | Yes *(`Obfy.MSBuild`)* | Yes | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **Visual Studio** | Yes *(`Obfy.VisualStudio` VSIX)* | Yes | Yes | Yes | Yes | Yes (2005–2026) | — | — | — |
| **Rider** | Yes *(`Obfy.Rider` plugin)* | — | — | Yes | — | Yes (2026.2) | — | — | — |
| **VS Code** | Yes *(`Obfy.VSCode`)* | — | — | — | — | — | — | — | — |
| **NuGet / `dotnet tool`** | Yes (`Obfy`, `Obfy.MSBuild`, `Obfy.Attributes`, `Obfy.Licensing`, `Obfy.Diagnostics`) | Private pkg | Yes | Some pkgs | Ultimate | Yes (smoothest) | Yes | Yes | Yes |
| **GitHub Actions** | Yes *(Official `action.yml`)* | Yes | — | Official action | Yes | Yes | Yes | Yes | Official action |
| **Azure DevOps** | Partial | Yes | Yes | Official task | Yes | Yes | Yes | Yes | Yes |
| **Solution / closed-set** | Yes *(+ IVT closure)* | — | — | — | — | — | — | — | — |
| **Mapping file** | Yes *(+ decoder & private PDBs)* | Yes | Yes | Yes | Yes | Encrypted symbols | — | Partial | — |
| **Source-level (Roslyn)** | Yes | — | — | — | — | — | — | — | — |
| **Config wizard** | Yes *(+ `Obfy.Attributes` & rules)* | — | — | — | — | Attribute-first | Attributes | XML | JSON |

Obfy ships `dotnet tool install --global Obfy` (framework-dependent, .NET 10), **`Obfy.MSBuild`** (in-graph `PackageReference` with `build/` & `buildTransitive/` props/targets and bundled CLI), **`Obfy.Attributes`** (zero-dep `netstandard2.0` attributes stripped at obfuscation time), **`Obfy.Licensing`** (zero-dep `netstandard2.0;net10.0` offline RSA-3072 licensing SDK), **`Obfy.Diagnostics`** (zero-dep `netstandard2.0;net10.0` crash telemetry bridges + AES-GCM symbol vaults), **`Obfy.VisualStudio`** (out-of-process `VisualStudio.Extensibility` VSIX for Visual Studio 2022 17.14+ / 2026), **`Obfy.Rider`** (Kotlin/Gradle plugin for JetBrains Rider 2024.3–2026.x+), and **`Obfy.VSCode`** (`TaskProvider`, Command Palette actions, schema validation, `$obfy` problem matcher). **Azure DevOps** remains **Partial** (script snippet, not a marketplace task).

**Solution / closed-set:** drop or pass a `.sln` / `.slnx` / `.csproj`, or two or more assemblies, and Obfy renames in-set public APIs together, traverses `[InternalsVisibleTo]` friend edges cohesively (`preserveInternalsVisibleTo`), emits ordinally sorted merged symbol maps (`SymbolMapMerger`), and packs each entry-point output. Commercial tools usually get a similar effect via merge/link or a vendor project file; this row is Obfy’s first-class CLI/UI/VSIX path, not a claim that others cannot take more than one assembly.

Reactor’s **$249 single-developer license excludes build servers**. CI needs the $549 company license.

---

## Enterprise and ISV extras

| Feature | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel | ArmDot | DNGuard |
|---------|:----:|:-----------:|:-------------:|:------------:|:-----:|:------:|:-------:|
| **Error reporting / crash analytics** | Yes *(`Obfy.Diagnostics` bridges for Sentry/App Insights/Datadog/OTel)* | — | Yes (hosted SaaS) | — | — | — | — |
| **License / trial / HWID** | Yes *(`Obfy.Licensing` RSA-3072 + HWID + Studio + Shelf Life)* | Shelf Life | — | Yes | Separate SKU | Yes | Yes (Enterprise) |
| **DLL merging** | Yes | Linking | Yes | Yes | Enterprise+ | — | — |
| **Solution / closed-set rename** | Yes *(+ IVT closure)* | — | — | — | — | — | — |
| **Assembly embedding** | Yes | — | Yes | Yes | Yes | Yes (managed + unmanaged) | — |
| **RASP** | Yes *(Desktop + Mobile RASP + callbacks + expiry)* | Yes | Tamper (Pro) | — | — | — | HVM runtime |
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

**Main additions beyond v2.0.0 (`v2.1.0`–`v2.3.0`: `COMP-01`–`COMP-08` + `BEST-00`–`BEST-08`)**

- **Native, Multi-VM & JIT hooks:** Polymorphic **`ObfyVM v2` Multi-VM** (`virtualization.vmInstances: 1–4` independent per-build ISAs) + native-hosted strict-C11 125-opcode VM interpreter (`vm_core.c` in `Obfy.NativeHost` across all 4 RIDs, AES-256-GCM `ONV1` overlay stripping managed loop/bytecode) + 5-family polymorphic anti-decompiler traps; multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) with per-build polymorphic 64-byte key-schedule bytecode (`packing.polymorphicKeySchedule`), `SelfContained` (`dotnet_root`), single-file compressed runtime bundling (`packing.singleFileBundle`, `OBB1`/`OBR1`), and **ReadyToRun (`RTR\0`) stale-header detection & stripping**; **4-RID `JitHookMethodEncryption`** + full generic method/type IL encryption; and opt-in Pre-JIT **`NativeOffload v2`** covering integer, scalar `float`/`double`, unmanaged primitive pointers (`byte*`/`int*`/`long*`/`double*`/`void*`), and GC-pinned managed `ref`/`out` parameters across Win64, SysV AMD64, and **ARM64 (AAPCS64)**.
- **Licensing, Crash Telemetry, Compliance & Benchmarks (`BEST-00`–`BEST-05`, `BEST-07`):** Free MIT 100% offline **RSA-3072 Software Licensing** (`Obfy.Licensing`, `[ObfyRequireLicense]`, `ObfyHardwareId`, `obfy license` CLI, and visual Desktop **Licensing Studio**); zero-dependency **Crash Telemetry Bridges** (`Obfy.Diagnostics`: Sentry, Azure Application Insights, Datadog, OpenTelemetry + AES-256-GCM `OBFYMAP1` encrypted symbol vaults); **SARIF 2.1.0** (`--report *.sarif`) & **CycloneDX 1.5 JSON SBOM** (`--report *.cdx.json`) compliance reports; Desktop **Side-by-Side (Before vs. After) Preview Inspector**; and the public reproducible **ILSpy 11.2 Benchmark Suite** (`Tests/Obfy.Benchmarks` + `docs/Benchmark-Report.html`, **100.0 / 100** resistance, **25/25** live execution pass rate).
- **RASP, Diagnostics & Reproducibility (`COMP-01`–`COMP-03`, `COMP-06`, `COMP-07`, `BEST-03`, `BEST-08`):** Application-aware desktop & **Mobile RASP** (`enableMobileRasp`: Android/iOS root/jailbreak + `/proc/self/maps` Frida/Magisk/Xposed/Substrate) callbacks (`[ObfyRaspCallback]` including `LicenseInvalid`) & cross-profile UTC shelf-life checks (`ShelfLife`, Priority 17); stack-trace decoder (`obfy decode-trace`, Desktop UI, multi-module `[ModuleLabel] ` disambiguation) & remapped private Portable PDBs (`--private-pdb`); zero-dep `Obfy.Attributes` (auto-stripped) + declarative `inclusions.rules`/`exclusions.rules` selectors; deep `FrameworkAutoExclusionAnalyzer` (EF Core, ASP.NET Core, SignalR, Serialization/RPC, MediatR, AutoMapper, Orleans, LINQ, Avalonia, Dapper, Godot C#, Refit, MassTransit, FluentValidation) + pre-flight Reflection Risk Analyzer (`obfy analyze`) & **`obfy trace` exclusion lockfiles**; and deterministic reproducible builds (`--reproducible`/`--seed` via `ObfyRandom`) + solution-wide `[InternalsVisibleTo]` closure.
- **Renaming, Anti-RE & XAML/XBF:** Overload induction, `GenericParam`, `renameEntryPoint`, `renameInternalVirtuals`, **`RewriteXaml`** (WPF BAML + embedded `.xaml` + **WinUI `.xbf` v2** via `XbfDocument` + DP/INPC/`[CallerMemberName]`), `UnmanagedStrings`, `InlineStrings`, `cacheStrings`, stateless 4-round ARX constants + multi-level `Int32`/`Int64` MBA, `OutlineMethods`, `ReferenceProxy` CSPRNG layout seeding & dispersal, `AntiMetadataAnalysis`, cross-platform `AntiDebug` + `antiDebugStealth`, `AntiDump` Windows x86/x64/ARM64 `dbghelp`/`dbgcore` + **Windows process DACL (`advapi32!SetSecurityInfo`) & `SetErrorMode`**, `AntiTamper` Authenticode + `verifyInMemoryIl`, and steganographic HMAC-SHA256 watermarking.
- **Ecosystem & Platforms:** `.NET 11` startup/reference test matrix, Blazor WASM Webcil v0/v1 + Playwright headless browser E2E, `com.obfy.unity` Unity UPM package (`IPreprocessBuildWithReport` / `IPostBuildPlayerScriptDLLs`, Project Settings UI, auto `link.xml`), `Obfy.MSBuild` `PackageReference`, `Obfy.VisualStudio` (VS 2022 17.14+ / 2026 VSIX), `Obfy.Rider` (JetBrains Rider 2024.3–2026.x+ plugin), `Obfy.VSCode` (`TaskProvider` + commands), official cross-platform GitHub Action (`action.yml`), and 6-pass `.csproj`-aware Roslyn source mode.

**Weaknesses**

- No vendor-hosted crash-reporting SaaS portal (SmartAssembly's hosted web portal); Obfy instead ships zero-dependency `Obfy.Diagnostics` bridges for Sentry, Azure Application Insights, Datadog, and OpenTelemetry.
- Account-gated external distribution steps (`COMP-08`) remain: configuring EV/OV Authenticode signing certificate secrets (`OBFY_SIGN_CERT_BASE64`), approving NuGet.org publication in the `nuget-publish` GitHub Environment, uploading marketplace listings (`Obfy.VisualStudio`, `Obfy.Rider`, `Obfy.VSCode`), and cloud CI runners for Unity Development Player and physical MAUI iOS/Android devices.
- WebView2 desktop GUI and managed `VirtualProtect` method-IL decryption remain Windows-only (CLI, 4-RID native hosts, 4-RID JIT hooks, native C11 VM, `Obfy.Licensing`, `Obfy.Diagnostics`, Rider & VS Code plugins run cross-platform on Windows, Linux, and macOS).
- Smaller public community footprint than 20-year-old commercial incumbents.
- Source mode covers 6 Roslyn passes; assembly-only features (virtualization, method encryption, native offloading, packing) still require compiled input.

**Best for:** Modern .NET 8–11 individuals, indie ISVs, and enterprise teams wanting #1 protection depth (Multi-VM, native C11 VM, 4-RID JIT hooks, `NativeOffload v2`, desktop & Mobile RASP), free offline RSA-3072 licensing, crash telemetry bridges, SARIF/SBOM compliance, reproducible benchmarks, and VS/Rider/VS Code/MSBuild/Unity tooling at $0 under MIT.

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
| **Unity plugin** | Yes (`com.obfy.unity` UPM) | Community configs | UPM / unitypackage | — | — | — |
| **Source (Roslyn) mode** | Yes | — | — | — | — | — |
| **dotnet tool / NuGet** | Yes | Yes | Yes | — | — | — |

### .NET version support (open source)

| Platform | Obfy | Obfuscar | BitMono | JIEJIE.NET | ConfuserEx / forks | LoGiC.NET |
|----------|:----:|:--------:|:-------:|:----------:|:------------------:|:---------:|
| **.NET 11** | Yes *(main)* | — (not yet noted) | — (not yet noted) | — | — | — |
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

**Distribution notable to BitMono:** legacy Unity `.unitypackage` (2018–19) and an in-browser web obfuscator at [bitmono.dev](https://bitmono.dev). Obfy now matches BitMono's MSBuild (`Obfy.MSBuild`), official GitHub Action (`action.yml`), and Unity UPM `.tgz` (`com.obfy.unity`) packaging alongside `dotnet tool install --global Obfy`.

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
| **Best Unity story (OSS)** | Obfy / BitMono | Obfy ships `com.obfy.unity` UPM (`IPostBuildPlayerScriptDLLs` hooks, Project Settings UI, auto `link.xml`, stripped attributes); BitMono also offers legacy `.unitypackage` |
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

## Gap analysis: what Obfy still has open

All engineering and platform-moat items (`OBF-001`..`OBF-045`, `AUD-001`..`AUD-018`, `COMP-01`..`COMP-08`, and `BEST-00`..`BEST-08`) have shipped in **`v2.3.0`** — including polymorphic `ObfyVM v2` Multi-VM, native C11 VM `vm_core.c`, 4-RID JIT hooks, `NativeOffload v2` (FP + ARM64 + pointers + GC-pinned `ref`/`out`), single-file native bundle, WinUI `.xbf` v2 rewriting, desktop & Mobile RASP + shelf-life, free offline RSA-3072 `Obfy.Licensing` + Desktop Licensing Studio, `Obfy.Diagnostics` crash telemetry bridges, SARIF 2.1.0 & CycloneDX 1.5 SBOM reports, reproducible ILSpy 11.2 benchmarks (**100.0/100**), stack-trace decoder + private PDBs, `Obfy.Attributes`, `Obfy.MSBuild`, `Obfy.VisualStudio` VSIX, `Obfy.Rider` plugin, `Obfy.VSCode`, `com.obfy.unity` UPM, `.NET 11` matrix, and Blazor Playwright E2E. Remaining items are account-gated external distribution steps and intentionally out-of-scope vendor services:

### Open (account-gated external distribution & mobile device CI)

| Feature | Difficulty | Value | Who has it | Notes |
|---------|------------|-------|------------|-------|
| **EV/OV Authenticode signing secrets & Marketplace uploads (`COMP-08`)** | Low–Medium | High | Reactor, Dotfuscator, SmartAssembly, Eazfuscator | `release.yml`, `publish.yml`, `action.yml`, and `build/Sign-Authenticode.ps1` are shipped; remaining external steps require certificate secrets (`OBFY_SIGN_CERT_BASE64`), approving NuGet.org release publish, and uploading VS/Rider/VS Code extensions to marketplaces. |
| **Mobile MAUI (iOS/Android) & hosted Unity player CI** | Medium | Medium | Dotfuscator (MAUI), Reactor / Eazfuscator (Unity) | Windows MAUI, Blazor WASM Playwright E2E, Mobile RASP unit tests, and `com.obfy.unity` Roslyn + E2E tests run in CI; hosted Unity Development Player and physical iOS/Android device jobs require macOS Xcode / Android SDK / Unity Editor runners. |
| **Linux/macOS GUI** | Medium | Low–Medium | ArmDot, Eazfuscator | CLI, 4-RID native hosts, 4-RID JIT hooks, native C11 VM, `Obfy.Licensing`, `Obfy.Diagnostics`, Rider & VS Code plugins run cross-platform; desktop GUI stays Windows WebView2. |

### Out of scope (adjacent vendor SaaS / kernel drivers)

| Feature | Difficulty | Value | Notes |
|---------|------------|-------|-------|
| **Hosted error / crash reporting SaaS portal** | High | Low | SmartAssembly’s hosted SaaS niche. Obfy instead ships zero-dependency `Obfy.Diagnostics` bridges for Sentry, Azure Application Insights, Datadog & OpenTelemetry + AES-256-GCM `OBFYMAP1` symbol vaults. |
| **Kernel-mode anti-dump / anti-cheat driver** | Very high | Out of scope | Obfy hardens user-mode boundaries (Windows process DACL + `SetErrorMode` + `RLIMIT_CORE=0` / `PR_SET_DUMPABLE=0`). |

---

## Recommendations for Obfy development

Aligned with [Roadmap.md](Roadmap.md).

1. **Complete external distribution credentials (`COMP-08`):** Configure `OBFY_SIGN_CERT_BASE64` for EV/OV Authenticode signing, approve NuGet.org publication for all 5 packages (`Obfy`, `Obfy.MSBuild`, `Obfy.Attributes`, `Obfy.Licensing`, `Obfy.Diagnostics`), and publish marketplace listings for `Obfy.VisualStudio`, `Obfy.Rider`, and `Obfy.VSCode`.
2. **Add hosted Unity Development Player & MAUI iOS/Android device CI** when runner/toolchain budget permits, keeping current platform claims honest until those jobs run.
3. **Keep out-of-scope boundaries firm:** Do not build a vendor-hosted crash-reporting SaaS or kernel-mode drivers; keep Obfy self-contained, offline-capable, and MIT-licensed.

---

## When to choose each tool

| Scenario | Recommended |
|----------|-------------|
| **Free, modern .NET, more than renaming** | Obfy |
| **Free rename-only, Linux CI, huge community** | Obfuscar |
| **Free, Unity, break decompilers** | BitMono |
| **Free, merge / closed-set + UI** | Obfy |
| **Maximum protection per dollar ($0 MIT)** | Obfy (30.0/30, Multi-VM, C11 VM, Licensing, Telemetry) |
| **Commercial perpetual all-in-one (Windows)** | .NET Reactor ($249 / $549 company) |
| **Commercial Linux CI + VM + licensing** | Obfy ($0 MIT) or ArmDot ($499) |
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

The Oct–Nov 2026 cycle was a **.NET 11 wave** across commercial tools. With **`v2.3.0`** (`OBF-001`..`045`, `AUD-001`..`018`, `COMP-01`..`08`, and `BEST-00`..`08`), Obfy closed every technical feature gap — moving from **9.0 / 15** (v2.0.0) to a perfect **15.0 / 15** on the historical baseline rubric and **30.0 / 30 (undisputed #1, +9.5 pts ahead of .NET Reactor's 20.5 / 30)** on the full 2026 rubric in [`docs/Commercial-Comparison.html`](Commercial-Comparison.html), backed by a **100.0 / 100** live-executed ILSpy 11.2 benchmark score in [`docs/Benchmark-Report.html`](Benchmark-Report.html).

**Use Obfy** when you want MIT-licensed, documented, modern .NET 8–11 obfuscation with polymorphic `ObfyVM v2` Multi-VM + native C11 VM, 4-RID JIT hooks, `NativeOffload v2`, desktop & Mobile RASP callbacks, free offline RSA-3072 licensing (`Obfy.Licensing` + Licensing Studio), zero-dependency crash telemetry bridges (`Obfy.Diagnostics`), SARIF/CycloneDX compliance, framework-safe analysis + `obfy trace`, reproducible builds, and VS/Rider/VS Code/MSBuild/Unity tooling at $0.

**Evaluate alternatives** only if you specifically require a vendor-hosted crash-analytics SaaS portal (SmartAssembly) or a paid commercial SLA contract (Dotfuscator / Reactor).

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

The review covers `v2.0.0` through **`v2.3.0`** (Waves 1–22, all `OBF-001`..`OBF-045`, `AUD-001`..`AUD-018`, `COMP-01`..`COMP-08`, and `BEST-00`..`BEST-08` Done) using the [VM encoder](../Src/Obfy.Core/Virtualization/VmEncoder.cs), [native packer](../Src/Obfy.Core/Utilities/NativePacker.cs), [`Obfy.Licensing`](../Src/Obfy.Licensing/), [`Obfy.Diagnostics`](../Src/Obfy.Diagnostics/), [reproducible benchmark suite](../Tests/Obfy.Benchmarks/), and repository tests. These links describe test coverage, without implying a fresh test run here.

- [VM dispatch](../Tests/Obfy.Tests/Wave3VmAotAndAntiDecompilerTests.cs), [Tier 2 EH](../Tests/Obfy.Tests/Wave5VmTier2Tests.cs), [Tier 3 polymorphic VM / generics / structs / `byref`](../Tests/Obfy.Tests/Wave8VmTier3Tests.cs), [Polymorphic Multi-VM & Benchmarks](../Tests/Obfy.Tests/Wave20PolymorphicVmAndBenchmarksTests.cs), and [Webcil and Unity](../Tests/Obfy.Tests/Wave5WebcilAndPlatformExclusionsTests.cs)
- [Assembly transformations](../Tests/Obfy.Tests/Wave3IlAndAotTechniquesTests.cs), [metadata and renaming](../Tests/Obfy.Tests/Wave4MetadataAndRenamingTests.cs), [outlining and watermarking](../Tests/Obfy.Tests/Wave3OutliningAndStegWatermarkTests.cs), [UnmanagedStrings & AntiMetadataAnalysis](../Tests/Obfy.Tests/Wave8UnmanagedStringAndAntiMetadataTests.cs), [stateless ARX constants](../Tests/Obfy.Tests/Wave9AntiTamperAndStatelessConstantsTests.cs), and [RefProxy dispersal](../Tests/Obfy.Tests/Wave9ClosedSetAndRefProxyTests.cs)
- [BAML/XAML rewriting](../Tests/Obfy.Tests/Wave10BamlAndXamlRewriterTests.cs), [WPF `--smoke` rewrite](../Tests/Obfy.ScenarioTests/WpfRewriteTests.cs), [JIT hook](../Tests/Obfy.Tests/Wave11JitHookTests.cs), [multi-RID NativeHost](../Tests/Obfy.Tests/Wave12AMultiRidNativeHostTests.cs), [SelfContained NativeHost](../Tests/Obfy.Tests/Wave12BSelfContainedNativeHostTests.cs), [Pre-JIT NativeOffload](../Tests/Obfy.Tests/Wave12CNativeOffloadTests.cs), and [NativeOffload v2 pointers & pinned `ref`/`out`](../Tests/Obfy.Tests/Wave22NativeOffloadV2Tests.cs)
- [Offline RSA-3072 Licensing](../Tests/Obfy.Tests/Wave19LicensingTests.cs), [Enterprise Platform (`obfy trace`, `Obfy.Diagnostics`, SARIF/SBOM, Mobile RASP, ReadyToRun)](../Tests/Obfy.Tests/Wave21EnterprisePlatformTests.cs), [Roslyn passes](../Tests/Obfy.Tests/Wave3SourceParityTests.cs), [`.csproj` source loading](../Tests/Obfy.Tests/Wave7SourceProjectAndDataPolishTests.cs), [lazy MethodEncryption & compressed launcher](../Tests/Obfy.Tests/Wave6MethodCryptAndManagedPackerTests.cs), and [NativeHost BOOTSTRAP hardening](../Tests/Obfy.Tests/Wave6NativeHostBootstrapHardeningTests.cs)

### Obfy product docs (this repo)

- [Commercial-Comparison.html](Commercial-Comparison.html) — interactive HTML comparison (30-pt & 15-pt scoreboards, 43-row matrix, 5-year TCO calculator)
- [Benchmark-Report.html](Benchmark-Report.html) — reproducible live-executed ILSpy 11.2 decompiler-resistance & performance report (**100.0 / 100** on `Maximum`, 25/25 pass)
- [Techniques.md](Techniques.md) — what each Obfy pass actually does
- [Roadmap.md](Roadmap.md) — shipped vs remaining `COMP-08` & platform items
- [Platforms.md](Platforms.md) — runtime profiles

---

*Last updated: 29 December 2026 (Obfy `main` through `v2.1.0` + `COMP-01`–`COMP-07` + `Obfy.VisualStudio` + `com.obfy.unity`). GitHub statistics and vendor versions/prices retain their 4 December 2026 sampling baseline (gated or quote-only prices retained from September and flagged inline).*
