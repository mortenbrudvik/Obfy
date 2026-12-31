# Open-Core Architecture

**Status:** Approved foundation (v2.3.x / v2.4.0)  
**Audience:** Maintainers (Morten / Obfy core), future Obfy.Pro contributors  
**Goal:** Prepare Obfy for a commercial open-core edition **without paywalling or weakening anything in the MIT core**.

Obfy remains **100% MIT**. Every protection that ships in **v2.3** stays free forever, and Community + Pro ship on **matched version numbers** (e.g. `Obfy 2.4 Community` + `Obfy 2.4 Pro`) so the public MIT edition never looks frozen. Future paid value lives in a separate **private** repository (`Obfy.Pro`), consuming `Obfy.Core` strictly as a **NuGet package** (never a source reference or submodule), discovered only from user-specified paths (`--extensions-dir` / `OBFY_EXTENSIONS_PATH`), verified by Authenticode/strong-name signature, and unlocked with a portable offline license key. The MIT engine never degrades when a Pro key is missing.

This document is the contract for that split. A minimal, opt-in extension loader already exists in `Obfy.Core.Extensions` (see [Prototype](#prototype-shipped-in-this-pr)); license gating, Paddle, signed CI, and Unity Store packaging are follow-ups.

---

## 1. Boundary: MIT forever vs Pro later

### 1.1 Stays MIT forever (everything in v2.3)

Nothing below may be moved behind a paywall, stripped from default builds, or feature-gated by an Obfy product license:

| Area | Includes (non-exhaustive) |
|------|---------------------------|
| **Renaming** | Symbol renaming, overload induction, XAML/BAML/XBF rewrite, IVT preservation, Webcil, Unity `link.xml` |
| **Strings / constants** | XOR & AES-256 string encryption, inline/unmanaged strings, constant encryption, MBA expressions |
| **Control flow** | Switch flattening, opaque predicates, outlining, reference proxies |
| **Virtualization** | Polymorphic Multi-VM (`vmInstances`), Approach-B traps, native C11 VM (`virtualization.nativeVm`) |
| **Native / packing** | Multi-RID native host, self-contained / single-file bundle, JIT-hook method encryption, NativeOffload (x64/ARM64) |
| **Runtime checks** | Anti-debug / stealth, Mobile RASP, anti-dump, anti-decompiler, anti-tamper, shelf-life, watermark |
| **Licensing library** | `Obfy.Licensing` (RSA-3072 offline licenses for *customer apps*), `LicenseEnforcementObfuscator`, `obfy license`, Desktop Licensing Studio |
| **Diagnostics & compliance** | `Obfy.Diagnostics`, SARIF 2.1.0, CycloneDX 1.5 SBOM, encrypted symbol-map vaults |
| **Hosts & tooling** | CLI, Desktop Studio (WebView2), MSBuild `PackageReference`, GitHub Action, VS / Rider / VS Code extensions, Unity UPM `com.obfy.unity` |
| **Source mode** | All six Roslyn passes |

**Rule of thumb:** if it is documented as part of Obfy v2.3 (README, Competitive Comparison, `version.json` **2.3.0**), it is MIT forever.

`Obfy.Licensing` is a **customer-application** licensing SDK that Obfy injects into *their* binaries. Using that same library later to unlock *Obfy.Pro modules* is dogfooding, not converting the SDK into a product paywall for core features.

### 1.2 What may become Pro later (net-new modules only)

Pro SKUs may only add **new** modules that do not exist in the MIT tree. Candidates (illustrative — none are committed):

- Enterprise policy packs (org-wide allow/deny catalogs, signed policy bundles)
- Floating / seat-server license *brokers* that sit beside offline keys (core offline path stays free)
- Hosted crash/symbol portals beyond the MIT `Obfy.Diagnostics` bridges
- Specialized industry packs (e.g. additional game-engine or ERP adapters) that are not in MIT
- Optional advanced emitters or analysis passes invented after v2.3 and deliberately kept out of MIT

**Hard constraints:**

1. Pro must not remove, stub, or throttle a MIT technique when no key is present.
2. Pro must not fork a MIT technique into a “better Pro version” that leaves the MIT copy unmaintained — either contribute upstream or ship a *different* pass with a new id/priority.
3. Configuration keys for Pro live under an extension-owned root (e.g. `extensions.<id>.*`), never by renaming or reclaiming built-in `ObfySettings` properties.

---

## 2. How external modules plug in

### 2.1 Existing MIT seam (already shipped)

Built-in passes implement `IObfuscator` and are registered in `ObfuscationModule` (Autofac). `ObfuscationPipeline` runs enabled passes in `IObfuscator.Priority` order (see `ObfuscationPhase`). Post-write PE transforms use `IPePostProcessor`.

That strategy interface is the right execution contract. What was missing was **discovery and packaging** for assemblies that are not compiled into Obfy.Core.

### 2.2 New extension contract (`Obfy.Core.Extensions`)

| Type | Role |
|------|------|
| `IObfuscationExtension` | Package entry: `Id`, `DisplayName`, `MinCoreApiVersion`, `Settings`, `CreateObfuscators`, optional `CreatePePostProcessors` |
| `IObfuscationExtensionContext` | Host services (today: `ILoggerFactory` only) |
| `ObfuscationExtensionSettingDescriptor` | Metadata for future CLI / Studio / MSBuild surfaces |
| `ObfyExtensionAttribute` | Assembly marker so probe folders ignore ordinary dependencies |
| `ObfuscationExtensionApi.Version` | Contract version (`1.0.0`); independent of product `version.json` |
| `ObfuscationExtensionLoader` | Discovers extensions from assemblies or a directory |
| `ObfuscationExtensionRegistration` | Registers contributed `IObfuscator` instances into Autofac |

**Discovery (prototype):**

- Pattern: `*ObfyExtension*.dll` in an opt-in directory (`LoadFromDirectory`).
- Or explicit assemblies (`LoadFromAssemblies` / `LoadFromPath`).
- Requires `[assembly: ObfyExtension]` by default.
- Instantiates public parameterless `IObfuscationExtension` types.
- Skips packages whose `MinCoreApiVersion` is newer than `ObfuscationExtensionApi.Version`.
- Uses a collectible `AssemblyLoadContext` for file loads (so a rejected Pro candidate can be unloaded later).

**Default behavior:** CLI, Studio, and MSBuild **do not** probe the disk. Existing users keep exactly the built-in 24 obfuscators. Hosts that want extensions call the loader and `ObfuscationExtensionRegistration` explicitly (tests do this today; Pro hosts will later).

### 2.3 Settings and UI surface (CLI, Studio, MSBuild)

Phase 1 (this PR) only defines **descriptors**. Wiring is Phase 2+:

| Surface | Planned mapping |
|---------|-----------------|
| **Config** | Extension keys under `extensions.<id>.*`. `ConfigKeyValidator` / `obfy.schema.json` must grow an allowlist from loaded descriptors so Pro keys are not reported as unknown. Until then, Pro packages may ship a companion schema fragment. |
| **CLI** | `obfy --list-extensions`; enable via config or `--extension-setting extensions.<id>.enabled=true`; missing Pro module → clear message, exit 0 for core runs |
| **Studio** | Protection list appends cards from descriptors; gated cards show “Requires Obfy Pro” without disabling MIT cards |
| **MSBuild** | `ObfyExtension*` item group / `ObfyExtensionsPath` property; properties mirror dotted keys |

Built-in `ProtectionSession` technique ids and `techniques.json` remain the source of truth for MIT. Extensions never rewrite those tables in-proc; they **append**.

### 2.4 Pipeline ordering

- Extensions keep using `IObfuscator.Priority` and optional `IPePostProcessor.Order` (via `IObfuscationExtension.CreatePePostProcessors`).
- Reserved gaps for third parties (documented, not enforced): **26–29** (after method encryption, before control flow), **41–49** (after reference proxy, before renaming), **91–99** (after metadata cleanup).
- The sample no-op uses **26**.
- Colliding priorities are allowed (stable sort by registration order within the same priority); Pro modules should pick a documented slot and publish it.

### 2.5 Versioning and compatibility

| Layer | Policy |
|-------|--------|
| **Product** (`version.json`) | SemVer for Obfy releases; MIT features never removed for licensing reasons |
| **Extension API** (`ObfuscationExtensionApi.Version`) | Major bump = breaking contract change; Pro modules declare `MinCoreApiVersion` |
| **dnlib / Roslyn** | Extensions must target the same Obfy.Core TFM (`net10.0`) and may reference public Obfy.Core APIs only |
| **Binary loading** | **Never auto-load DLLs from user-writable folders** (such as `%LOCALAPPDATA%\Obfy\extensions`) to prevent DLL injection into a security tool. Load only when explicitly configured via `--extensions-dir` or `OBFY_EXTENSIONS_PATH`, and **require Pro extension DLLs to be signed with Odinova AS / vendor Authenticode & strong-name keys** before loading |

Compat guarantee for 1.x of the extension API: additive changes only (new optional interface members via new interfaces, not silent renames).

---

## 3. Pro unlock flow (dogfood `Obfy.Licensing`)

### 3.1 Where the check happens

```
[probe extensions/] → load candidate ALC → read package manifest / required feature
        → ObfyLicenseValidator.Validate(…, RequiredFeature: "pro.<module>")
        → on success: RegisterExtensions
        → on failure: skip module + user-visible message (core continues)
```

- **Product claim:** `obfy.pro` (distinct from customer-app product ids).
- **Feature claims:** code-feature flags only (`pro.unity`, `pro.vm`, `pro.native`, `pro.drm` — no `pro.support`, since support is a service SLA rather than a code feature).
- **Key material:** Compact **`OBFYLIC2` ECDSA P-256 (`ES256`, 64-byte IEEE P1363 signatures via built-in .NET `ECDsa` — never hand-rolled crypto)** alongside backward-compatible RSA-3072 (`OBFYLIC1`), with embedded revocation sets (`licensing.revokedLicenseIds`) and multi-key rotation (`publicKeys[]`) in MIT core so Community builds can validate Pro keys and revoke refunded/chargeback tokens.
- **Check site:** inside the Pro-aware host (future `Obfy.Pro.Host` or a thin loader shipped with Pro), **before** Autofac registration — never inside individual MIT obfuscators.

This PR does **not** implement the gate. The loader leaves an obvious seam: filter `ObfuscationExtensionLoadResult` before `RegisterLoadedExtensions`.

### 3.2 Without a key

| Situation | Behavior |
|-----------|----------|
| No Pro packages installed | Identical to today’s MIT product |
| Pro packages present, no / invalid / expired key | Packages **not registered**; CLI/Studio print a clear line per package (`Pro extension '…' not loaded: …`); pipeline runs MIT only |
| Key valid for subset of features | Only matching modules register |

The core never inserts nops, never lowers intensity, never delays runs.

### 3.3 Future Paddle purchase → key minting

1. Customer buys Obfy Pro (or a module SKU) on **Paddle** (sole Merchant of Record, 5% + $0.50; activated strictly after `≥5` qualified leads).
2. Paddle webhook hits a minimal **private** fulfillment service (not in this repo).
3. Service signs a compact **`OBFYLIC2` (ECDSA P-256)** token with the vendor private key (`ObfyLicenseSigner`): product `obfy.pro`, `features[]` (`pro.unity`, `pro.vm`, `pro.native`, `pro.drm`), `expiresUtc`, `maxMajorVersion`, customer/org metadata — **portable keys by default** (no fragile machine HWID lock, since CI runners change machines on every build).
4. Customer downloads the `.obfylic` file (or receives it by email) and sets `OBFY_PRO_LICENSE` (or passes it via config/CI secret).
5. Offline forever after minting — same trust model as `Obfy.Licensing` for end-user apps, with embedded revocation lists handling refunds and chargebacks.

---

## 4. Build / release impact (follow-ups)

| Item | Status | Notes |
|------|--------|-------|
| **Artifact Signing** (`$9.99/mo`) for released binaries | Follow-up (gated on `≥5` leads) | Extend `build/Sign-Authenticode.ps1` / `release.yml` with Microsoft Artifact Signing; verify Pro DLL signatures at load time |
| **Marketplace publishing** (Odinova AS) | Follow-up | Publish MIT extensions to VS Marketplace, Open VSX, JetBrains Marketplace, and OpenUPM; paid **Unity Pro ($79)** on Unity Asset Store |
| **Private `Obfy.Pro` repo** | Follow-up | Consumes public `Obfy.Core` **strictly as a NuGet package** (never a source reference or submodule), preventing quiet changes to MIT code; never required to build MIT |
| **NuGet** | Active | Keep publishing MIT packages (`Obfy`, `Obfy.MSBuild`, `Obfy.Attributes`, `Obfy.Licensing`, `Obfy.Diagnostics`, plus `Obfy.Core` for extension authors); Pro packages ship via private channel + license |

---

## 5. Risks

| Risk | Mitigation |
|------|------------|
| **Fork risk** | MIT allows forks that rebrand Pro ideas. Compete on velocity, trust, and signed Pro modules; do not weaken MIT to “force” purchases |
| **Trust** | Users must believe Pro DLLs are safe. Sign builds; publish hashes; load only from configured directories; prefer collectible ALCs |
| **Contributions & dual licensing** | External PRs to MIT stay MIT. To keep the option of dual-licensing *future* code or accepting patches into Pro cleanly, adopt a **DCO (Developer Certificate of Origin)** for MIT contributions (lightweight) and evaluate a **CLA** only if counsel wants assignment for a dual-license product line. Do not re-license existing contributors’ MIT history without permission |
| **Config unknown-keys** | Today `ConfigKeyValidator` flags keys not on `ObfySettings`. Extension keys need an allowlist once Studio/CLI accept them |
| **Support surface** | Pro modules must state supported `ObfuscationExtensionApi` versions; CI matrix tests Pro against N and N-1 MIT cores |
| **Priority collisions** | Document reserved slots; add a diagnostic when two extensions share Name or Id |

---

## 6. Phased implementation plan

Effort is engineering size (not calendar schedule): **S** ≈ small vertical slice, **M** ≈ multi-area wiring, **L** ≈ new service/repo.

| Phase | Work | Effort | Outcome |
|-------|------|--------|---------|
| **0 — Foundation (this PR)** | Design doc + `IObfuscationExtension` + loader + Autofac registration helper + sample no-op + tests | **S** | Opt-in API; zero behavior change for default users |
| **1 — Explicit host probing** | Explicit `--extensions-dir` / `OBFY_EXTENSIONS_PATH` in CLI (never auto-probe `%LOCALAPPDATA%`); `--list-extensions`; signature verification hook; log skips | **S** | Safe, opt-in discoverability without DLL-hijacking risk |
| **2 — Settings bridge** | Allowlist `extensions.<id>.*` keys in `ConfigKeyValidator` + schema fragment; Studio append-only cards; MSBuild items | **M** | Users can toggle extension options |
| **3 — License gate** | Compact `OBFYLIC2` (ECDSA P-256) + revocation/key rotation in `Obfy.Licensing`; Pro loader validates `.obfylic` + DLL signature before registration | **S–M** | Unlock path dogfoods vetted built-in .NET crypto |
| **4 — Obfy.Pro plumbing** | Private repo consuming `Obfy.Core` via NuGet + packaging + Unity Pro ($79); hold heavy Pro engine modules until `≥5` qualified leads confirm what buyers want | **M** | Ready to ship without speculative engine waste |
| **5 — Commerce (after `≥5` leads)** | Paddle (`5% + $0.50`) + fulfillment signer + EULA/procurement docs | **M** | Purchase → portable offline key |
| **6 — Trust & distribution** | Sigstore build provenance (`$0`, immediate) + Marketplace publishing under Odinova AS; Artifact Signing (`$9.99/mo`) activated after `≥5` leads | **M** | Signed supply chain; official IDE/Unity channels |

---

## 7. Prototype shipped in this PR

| Path | Purpose |
|------|---------|
| `Src/Obfy.Core/Extensions/*` | Public contract + loader + Autofac helper |
| `Tests/Obfy.Tests/Extensions/SampleNoopExtension.cs` | MIT sample package (`[ObfyExtension]`, priority 26 no-op) |
| `Tests/Obfy.Tests/Extensions/ObfuscationExtensionLoaderTests.cs` | Loader, API version skip, registration, pipeline no-op |

**Non-goals of the prototype:** license checks, disk probing in CLI/UI, schema changes, Pro repository.

---

## 8. Resolved Decisions (31 Dec 2026)

1. **First Pro SKU & demand gate:** The initial paid offer is commercial support (with explicitly budgeted support hours), Artifact-Signed binaries, and invoice/EULA/procurement paperwork (+ **Unity Pro `$79`**). Heavy Pro engine modules (async VM, `Span<T>` NativeOffload v3, offline trial/floating DRM) are built only after **`≥5` qualified leads** (`tally.so/r/e5LP7J`) show what buyers actually ask for.
2. **DCO vs. CLA:** **DCO-only** for MIT contributions. Single-author git history stays unencumbered, and proprietary code lives exclusively in private `Obfy.Pro`.
3. **License product ID & feature strings:** Product ID `obfy.pro`; code-feature strings: **`pro.unity`**, **`pro.vm`**, **`pro.native`**, **`pro.drm`** (no `pro.support`, because support is a service SLA rather than a code feature).
4. **Portable vs. HWID-locked Pro keys:** **Portable keys first** — CI build runners change hardware on every run, so Pro keys must not break on ephemeral runners.
5. **Extension probing & signature security:** **Never auto-load DLLs from user-writable folders** like `%LOCALAPPDATA%\Obfy\extensions` (DLL-injection vector into a protection tool). Load extensions **only** when explicitly pointed to via `--extensions-dir` or `OBFY_EXTENSIONS_PATH`, and **require Pro extension DLLs to be signed with the vendor key** before loading.
6. **PE post-processors:** Exposed directly on `IObfuscationExtension` via the optional default method `CreatePePostProcessors(IObfuscationExtensionContext)` in API `1.0.0` (registered alongside `IObfuscator` in `ObfuscationExtensionRegistration`).
7. **Commerce, signing & compact crypto:** **Paddle only** (`5% + $0.50`, activated after `≥5` qualified leads); Microsoft **Artifact Signing** (`$9.99/mo`, activated after `≥5` leads); compact `OBFYLIC2` signatures use **built-in .NET `ECDsa` P-256 (`ES256`, 64-byte signatures)** (or a vetted library — never hand-rolled crypto).
8. **Unity, Marketplaces & private repo boundary:** Free MIT `com.obfy.unity` on **OpenUPM** + paid **Unity Pro (`$79`)** on Unity Asset Store; marketplace publisher accounts under **Odinova AS** (VS Marketplace, Open VSX, JetBrains, OpenUPM). Private `Obfy.Pro` consumes `Obfy.Core` **strictly as a NuGet package** (never a source reference or submodule), and Community + Pro ship on **matched version numbers** (`2.4 Community` + `2.4 Pro`).

---

## Related reading

- [`IObfuscator`](../Src/Obfy.Core/Obfuscators/IObfuscator.cs) / [`ObfuscationPipeline`](../Src/Obfy.Core/Pipeline/ObfuscationPipeline.cs) / [`ObfuscationModule`](../Src/Obfy.Core/DependencyInjection/ObfuscationModule.cs)
- [`Obfy.Licensing`](../Src/Obfy.Licensing/) — offline RSA-3072 tokens reused for Pro unlock
- [`docs/Competitive-Analysis.md`](Competitive-Analysis.md) / [`docs/Roadmap.md`](Roadmap.md)
- [`LICENSE`](../LICENSE) — MIT
