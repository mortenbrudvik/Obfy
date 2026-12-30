# Obfy Public Reproducible Decompiler-Resistance & Performance Benchmark Report

> **Obfy:** `v2.2.0` · **Runtime:** `.NET 10.0.1` · **Decompiler:** `ILSpy 11.2.0` · **OS:** `Microsoft Windows 10.0.26300 (X64)` · **Seed:** `obfy-benchmark-v2` · **Generated:** `2026-12-30T21:24:54Z`

Reproduce locally with:
```bash
dotnet run --project Tests/Obfy.Benchmarks -c Release -- --output-dir docs --seed obfy-benchmark-v2
```

## Preset Summary (Averaged Across 5 Workloads)

| Protection Tier | Functional Pass | Resistance Score | Identifiers Destroyed | Secrets Eliminated | Constants Eliminated | ILSpy Recompile Errors | Build Time | Size Delta | Cold Start | Warm Overhead |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| **Baseline** | 5/5 | **0.0 / 100** | 0.0% | 0.0% | 0.0% | 1.0 | 0.0 ms | +0.0% | 31.90 ms | 0.87x |
| **Low (Minimal)** | 5/5 | **26.9 / 100** | 100.0% | 0.0% | 0.0% | 1.0 | 111.0 ms | -4.9% | 14.94 ms | 0.82x |
| **Standard** | 5/5 | **59.1 / 100** | 100.0% | 100.0% | 0.0% | 3.8 | 46.1 ms | +47.3% | 19.43 ms | 1.01x |
| **High (Aggressive + MBA)** | 5/5 | **96.7 / 100** | 100.0% | 100.0% | 95.0% | 21.8 | 200.0 ms | +1004.4% | 82.61 ms | 23.43x |
| **Maximum (ObfyVM v2 Multi-VM)** | 5/5 | **100.0 / 100** | 100.0% | 100.0% | 100.0% | 55.4 | 516.1 ms | +3359.1% | 220.44 ms | 219.21x |

## Per-Workload Breakdown

| Workload | Tier | Pass | Score | IDs | Secrets | Consts | ILSpy Errors | Goto/Switch | Expansion | VM Instances | Size | Build |
|---|---|:---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Crypto & Pricing Engine | Baseline | ✅ | **0.0** | 0/6 | 0/4 | 0/4 | 1 | 0 | 1.00x | 0 | 4.0 KB | 0 ms |
| Crypto & Pricing Engine | Low (Minimal) | ✅ | **26.6** | 6/6 | 0/4 | 0/4 | 1 | 0 | 0.97x | 0 | 4.0 KB | 332 ms |
| Crypto & Pricing Engine | Standard | ✅ | **57.6** | 6/6 | 4/4 | 0/4 | 1 | 6 | 3.51x | 0 | 6.0 KB | 57 ms |
| Crypto & Pricing Engine | High (Aggressive + MBA) | ✅ | **97.7** | 6/6 | 4/4 | 4/4 | 40 | 53 | 46.22x | 0 | 49.5 KB | 280 ms |
| Crypto & Pricing Engine | Maximum (ObfyVM v2 Multi-VM) | ✅ | **100.0** | 6/6 | 4/4 | 4/4 | 61 | 147 | 178.34x | 2 | 150.0 KB | 509 ms |
| Async, LINQ & Generics | Baseline | ✅ | **0.0** | 0/7 | 0/2 | 0/3 | 1 | 0 | 1.00x | 0 | 7.5 KB | 0 ms |
| Async, LINQ & Generics | Low (Minimal) | ✅ | **27.2** | 7/7 | 0/2 | 0/3 | 1 | 0 | 1.37x | 0 | 7.5 KB | 103 ms |
| Async, LINQ & Generics | Standard | ✅ | **65.9** | 7/7 | 2/2 | 0/3 | 15 | 7 | 6.14x | 0 | 9.5 KB | 59 ms |
| Async, LINQ & Generics | High (Aggressive + MBA) | ✅ | **97.7** | 7/7 | 2/2 | 3/3 | CRASH | 0 | 0.00x | 0 | 54.5 KB | 277 ms |
| Async, LINQ & Generics | Maximum (ObfyVM v2 Multi-VM) | ✅ | **100.0** | 7/7 | 2/2 | 3/3 | 91 | 144 | 188.17x | 2 | 155.0 KB | 469 ms |
| JSON & Reflection DTOs | Baseline | ✅ | **0.0** | 0/3 | 0/2 | 0/4 | 1 | 0 | 1.00x | 0 | 5.0 KB | 0 ms |
| JSON & Reflection DTOs | Low (Minimal) | ✅ | **27.7** | 3/3 | 0/2 | 0/4 | 1 | 0 | 1.70x | 0 | 4.5 KB | 50 ms |
| JSON & Reflection DTOs | Standard | ✅ | **57.6** | 3/3 | 2/2 | 0/4 | 1 | 6 | 4.37x | 0 | 7.0 KB | 41 ms |
| JSON & Reflection DTOs | High (Aggressive + MBA) | ✅ | **97.7** | 3/3 | 2/2 | 4/4 | CRASH | 0 | 0.00x | 0 | 49.5 KB | 162 ms |
| JSON & Reflection DTOs | Maximum (ObfyVM v2 Multi-VM) | ✅ | **100.0** | 3/3 | 2/2 | 4/4 | CRASH | 0 | 0.00x | 2 | 153.5 KB | 487 ms |
| EH Filters, Structs & ByRef | Baseline | ✅ | **0.0** | 0/5 | 0/2 | 0/4 | 1 | 0 | 1.00x | 0 | 4.0 KB | 0 ms |
| EH Filters, Structs & ByRef | Low (Minimal) | ✅ | **26.6** | 5/5 | 0/2 | 0/4 | 1 | 0 | 0.97x | 0 | 4.0 KB | 44 ms |
| EH Filters, Structs & ByRef | Standard | ✅ | **57.0** | 5/5 | 2/2 | 0/4 | 1 | 6 | 3.13x | 0 | 6.5 KB | 39 ms |
| EH Filters, Structs & ByRef | High (Aggressive + MBA) | ✅ | **92.7** | 5/5 | 2/2 | 3/4 | 42 | 49 | 41.77x | 0 | 49.0 KB | 157 ms |
| EH Filters, Structs & ByRef | Maximum (ObfyVM v2 Multi-VM) | ✅ | **100.0** | 5/5 | 2/2 | 4/4 | CRASH | 0 | 0.00x | 2 | 149.5 KB | 453 ms |
| Licensed & RASP-Gated App | Baseline | ✅ | **0.0** | 0/3 | 0/2 | 0/4 | 1 | 0 | 1.00x | 0 | 3.5 KB | 0 ms |
| Licensed & RASP-Gated App | Low (Minimal) | ✅ | **26.6** | 3/3 | 0/2 | 0/4 | 1 | 0 | 0.94x | 0 | 3.0 KB | 26 ms |
| Licensed & RASP-Gated App | Standard | ✅ | **57.6** | 3/3 | 2/2 | 0/4 | 1 | 6 | 4.40x | 0 | 5.5 KB | 35 ms |
| Licensed & RASP-Gated App | High (Aggressive + MBA) | ✅ | **97.7** | 3/3 | 2/2 | 4/4 | 27 | 53 | 64.77x | 0 | 47.0 KB | 123 ms |
| Licensed & RASP-Gated App | Maximum (ObfyVM v2 Multi-VM) | ✅ | **100.0** | 3/3 | 2/2 | 4/4 | 125 | 161 | 267.76x | 2 | 163.5 KB | 662 ms |

## Scoring Methodology

Every workload is compiled with Roslyn (`Release`), obfuscated in deterministic `--reproducible` mode, executed in an isolated collectible `AssemblyLoadContext` to verify 100% output equivalence, and decompiled with real **ILSpy (`ICSharpCode.Decompiler`)** whose C# output is fed back into Roslyn to measure recompilation failure.

- **25% Identifier Destruction:** % of tracked internal type/method/field names absent from both CLI metadata and ILSpy C#.
- **25% Secret String Elimination:** % of tracked secret literals absent from both `#US` IL instructions and ILSpy C#.
- **20% Magic Constant Elimination:** % of tracked numeric constants absent from both plaintext IL (`ldc.i4`) and ILSpy C#.
- **20% Structural Decompiler Destruction:** ILSpy crashes, Roslyn recompilation error count, `goto`/`switch` CFG density, and code expansion ratio.
- **10% Runtime Hardening Depth:** Active protection layers plus multi-VM (`ObfyVM v2`) ISA partitioning bonus.
