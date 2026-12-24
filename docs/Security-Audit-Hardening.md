# Security Audit & Hardening Plan

This document records the 4-track defensive reverse-engineering and hardening audit of Obfy and the resulting 3-wave hardening backlog (`AUD-001`–`AUD-018`).

## 1. Audit Scope & Methodology

- **Baseline commit:** `ace5ab6` (`.NET 10`, `45/45` backlog items `OBF-001`..`OBF-045` complete, `3/3` CI checks green).
- **Review tracks:**
  - **Track A — Metadata & Surface Exposure:** Metadata removal, symbol renaming, string encryption, resource protection, XAML/BAML rewriting, and `AntiMetadataAnalysis`.
  - **Track B — Code & Control Transformations:** Control flow flattening (CFF), mixed Boolean-arithmetic (MBA), `ReferenceProxy`, VM Tier-3, and Pre-JIT native offload.
  - **Track C — Runtime Defenses & Packing:** Anti-Debug, Anti-Tamper, Anti-Dump, Method Encryption, Managed/Native Packer, and JIT-Hook execution.
  - **Track D — Empirical Static Inspection:** Black-box static inspection and execution verification on a synthetic `.NET 10` `SampleApp` protected with Obfy's full maximum stack in both standalone `.dll` (`out-dll`) and JIT-hook native-packed `.exe` (`out-packed`) modes.

## 2. Verified Strengths (Empirical Baseline)

Both protected outputs (`out-dll` and `out-packed`) executed cleanly and produced the exact expected output.

### Standalone Managed Output (`out-dll`)

- `0` plaintext `ldstr` secrets remaining in IL.
- Encrypted resource payload.
- `0` Debug Directory entries and stripped PDB paths.
- Scrubbed DOS stub, PE timestamp, and section metadata.
- `8/8` non-offloaded methods IL-encrypted (`7.74–7.93` Shannon entropy).
- Leaf kernels offloaded to encrypted `FieldRVA` x64 stubs behind `calli`.
- `<Module>..cctor` calls routed through `calli` reference proxies.

### Native-Packed JIT-Hook Output (`out-packed`)

- `0` sample secrets or identifiers visible statically.
- `0` unencrypted managed metadata markers (`BSJB`, `#US`, `#Strings`, `#Blob`).
- Zero decrypted disk writes during startup or execution.
- `SecureZeroMemory` applied to staging buffers and per-method JIT-hook temporary buffers.

## 3. Prioritized Findings & 3-Wave Hardening Backlog

### Summary

| Wave | Focus | Status | Items |
| --- | --- | --- | --- |
| Wave 1 | Managed Leak & Fingerprint Elimination | `Done` | `AUD-001`–`AUD-006` |
| Wave 2 | NativeHost, Packer & Runtime Integrity Hardening | `Planned` | `AUD-007`–`AUD-013` |
| Wave 3 | Deep VM, CFF, MBA & x64 Diversification | `Planned` | `AUD-014`–`AUD-018` |

### Hardening Wave 1 — Managed Leak & Fingerprint Elimination (`Done`)

| ID | Area | Finding & Hardening Action |
| --- | --- | --- |
| `AUD-001` | Metadata / Constants | Strip unused non-enum `const` (`FieldDef.IsLiteral`) fields and corresponding `Constant` Table `0x0B` rows (respecting `PreservePublicApi` and exclusions), and rename/strip VM internal `const` and enum fields. |
| `AUD-002` | Branding / Strings | Strip or encode plaintext `"Obfy"` branding and diagnostic strings across `Vm.cs`/`VmImporter.cs`, `MethodEncryptionObfuscator.cs`, `DecryptorIl.cs`, and `DependencyEmbeddingObfuscator.cs`. |
| `AUD-003` | Attributes / BAML | Strip `ObfuscationAttribute` (where `StripAfterObfuscation != false`) and `DescriptionAttribute` during `MetadataRemoval`, and strip `BamlLineNumberAndPositionRecord`/`BamlLinePositionRecord` in `XamlResourceRewriter` when `RemoveDebugInfo` is enabled. Unknown user-defined custom attributes are preserved by default to avoid breaking reflection-dependent apps. |
| `AUD-004` | Decryptor Binding | Bind `StringEncryption.PendingFallback` and `ConstantEncryption.PendingFallback` decryptors to `AntiTamper` `IntegrityBridgeSecret` / `UnmaskKey`. |
| `AUD-005` | Memory Protection / API Loading | Switch non-executable memory writes in `AntiDumpObfuscator.Wipe` and `MethodEncryptionObfuscator` from `PAGE_EXECUTE_READWRITE` (`0x40`) to `PAGE_READWRITE` (`0x04`); load `dbgcore.dll` via `LoadLibraryExW(LOAD_LIBRARY_SEARCH_SYSTEM32)` fallback. |
| `AUD-006` | PE Post-Processing | Remove `AntiMetadataPePostProcessor` self-fingerprints: avoid forcing `\| 0x80` on 100% of DOS stub bytes, randomize decoy stream count (`1–3`) and size (`32–256` bytes), and explicitly zero the PE Debug Directory if present. |

### Hardening Wave 2 — NativeHost, Packer & Runtime Integrity Hardening (`Planned`)

| ID | Area | Finding & Hardening Action |
| --- | --- | --- |
| `AUD-007` | NativeHost Exports | Eliminate the `Obfy.NativeHost.exe` Export Directory DLL name and `get_hostfxr_path` export leak present in every packed `.exe`. |
| `AUD-008` | NativeHost Strings & Binary Hygiene | Encode `host.c` plaintext strings (`Packed host...`, `BOOTSTRAP`, `CORECLR_*`/`DOTNET_*`, `ntdll.dll`) and construct/mask the `OJT1` magic byte-by-byte; add `-fvisibility=hidden` and `strip` to `build.sh`; scrub packed-host PE headers and Debug Directory. |
| `AUD-009` | Env Sanitization & Anti-Debug | Always run `sanitize_environment` in `host.c` when `OBFY_FLAG_JIT_HOOK` is set (not only when `OBFY_FLAG_ANTI_DEBUG` is set); clear `LD_PRELOAD`/`DYLD_INSERT_LIBRARIES` in `host_posix.c`; add `ProcessDebugObjectHandle (30)` and `ProcessDebugFlags (31)` checks to `host.c`. |
| `AUD-010` | Method Encryption Constants | Replace fixed cross-build `MethodEncryptionMetadata.Magic`, `TableNonceLo`/`TableNonceHi`, and static key-mask formula with per-build randomized values across `Obfy.Core`, `Obfy.PackedBootstrap`, rebuilt `Obfy.NativeHost`, and `sources.sha256`. |
| `AUD-011` | Native Offload Integrity | Authenticate `NativeOffloadObfuscator._blob` with a SHA-256 / HMAC tag verified before transitioning memory from `RW` to `RX`. |
| `AUD-012` | Host & In-Memory Integrity | Pin/authenticate `Obfy.PackedHostDigest` in `AntiTamper.VerifyPackedHostDigest()`, fold `VerifyInMemoryIl` into `_bridge` (reserving slots for critical helpers and `HasFieldRVA` blobs), and expand `host_core.c` `binding_hash` section coverage (`.rdata`/`.pdata`, `.init_array`/`.data.rel.ro`, `__mod_init_func`/`__DATA_CONST`). |
| `AUD-013` | JIT-Hook Self-Defense | Harden the `host.c` JIT hook with `clrjit` `.text` bounds and prologue detour verification, read-only sealing of `g_jit_entries`/`g_orig_compile_method`, and periodic anti-debug re-checks. |

### Hardening Wave 3 — Deep VM, CFF, MBA & x64 Diversification (`Planned`)

| ID | Area | Finding & Hardening Action |
| --- | --- | --- |
| `AUD-014` | MBA | Replace fixed 1-level textbook identities with randomized multi-level MBA covering `Int32`, `Int64`, and `Mul`. |
| `AUD-015` | Control Flow Flattening | Introduce diversified CFF state encodings (affine/Feistel), realistic bogus blocks, and data-dependent opaque predicates replacing uniform `InvalidOperationException` BCL tautologies. |
| `AUD-016` | VM Tier-3+ | Add handler cloning/diversification, live-state decoy integration, scrambled static dispatch tables, and encrypted `InitStatic` metadata arrays. |
| `AUD-017` | ReferenceProxy | Add per-build CSPRNG layout seeding, dummy-argument index folding, and flattening of pointer-table `.cctor`s. |
| `AUD-018` | Native x64 Compiler | Add `IlToX64Compiler` x64-level constant splitting, MBA lowering, randomized register/frame layout, scrambled switch jump tables, and a single-ABI targeting option. |

## 4. Known Threat-Model Boundaries

Self-contained offline obfuscation and native packing materially raise reverse-engineering cost and deter casual or automated extraction, but they cannot provide cryptographic secrecy against a determined offline analyst who holds the complete binary and execution environment. Any secret or business logic that requires true confidentiality must be kept off-client or protected behind external/server-side verification and secret delivery.
