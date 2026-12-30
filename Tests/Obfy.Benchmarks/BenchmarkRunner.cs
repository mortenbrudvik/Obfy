using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Autofac;
using dnlib.DotNet;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Attributes;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Licensing;

namespace Obfy.Benchmarks;

public sealed record BenchmarkProfileSpec(
    string Id,
    string Name,
    string Description,
    Func<BenchmarkWorkload, string?, ObfySettings> CreateSettings);

/// <summary>
/// Public, deterministic, reproducible Decompiler-Resistance &amp; Performance Benchmark Runner.
/// Compiles realistic C# workloads via Roslyn, obfuscates them across 5 protection tiers,
/// verifies 100% functional equivalence in an isolated <see cref="AssemblyLoadContext"/>,
/// decompiles every output with real ILSpy 11.2, checks Roslyn recompile failure, and measures
/// build time, binary size delta, cold-start latency, and warm execution throughput.
/// </summary>
public sealed class BenchmarkRunner
{
    private static readonly Regex GotoSwitchRegex = new(@"\b(goto|switch)\b", RegexOptions.Compiled);

    public static IReadOnlyList<BenchmarkProfileSpec> DefaultProfiles { get; } =
    [
        new BenchmarkProfileSpec(
            Id: "baseline",
            Name: "Baseline",
            Description: "Unobfuscated Release assembly (control).",
            CreateSettings: (_, _) => new ObfySettings { Level = ObfuscationLevel.Custom }),

        new BenchmarkProfileSpec(
            Id: "low",
            Name: "Low (Minimal)",
            Description: "Minimal preset: symbol renaming + debug metadata stripping.",
            CreateSettings: (_, _) =>
            {
                var s = new ObfySettings { Level = ObfuscationLevel.Minimal };
                s.ApplyLevel();
                return s;
            }),

        new BenchmarkProfileSpec(
            Id: "standard",
            Name: "Standard",
            Description: "Standard preset: renaming + AES-256 string encryption + switch CFG + attribute stripping.",
            CreateSettings: (_, _) =>
            {
                var s = new ObfySettings { Level = ObfuscationLevel.Standard };
                s.ApplyLevel();
                s.Level = ObfuscationLevel.Custom;
                if (!CanSafelyExecuteAntiDebugInProcess())
                    s.Protection.AntiDebug = false;
                return s;
            }),

        new BenchmarkProfileSpec(
            Id: "high",
            Name: "High (Aggressive + MBA)",
            Description: "Aggressive preset + Constant MBA + Polymorphic Anti-Decompiler + ReferenceProxy + Anti-Tamper.",
            CreateSettings: (_, _) =>
            {
                var s = new ObfySettings { Level = ObfuscationLevel.Aggressive };
                s.ApplyLevel();
                s.Level = ObfuscationLevel.Custom;
                s.ConstantEncryption.EnableMbaExpressions = true;
                s.Protection.AntiDecompiler.PolymorphicConfusion = true;
                // Managed MethodEncryption uses Windows VirtualProtect; keep cross-platform runs green on Linux/macOS.
                if (!OperatingSystem.IsWindows())
                {
                    s.Protection.MethodEncryption = false;
                    s.Protection.AntiDump = false;
                }
                if (!CanSafelyExecuteAntiDebugInProcess())
                    s.Protection.AntiDebug = false;
                return s;
            }),

        new BenchmarkProfileSpec(
            Id: "maximum",
            Name: "Maximum (ObfyVM v2 Multi-VM)",
            Description: "Aggressive + Multi-VM ObfyVM v2 (2 independent ISAs) + Constant MBA + OverloadInduction + OutlineMethods + RSA-3072 Licensing.",
            CreateSettings: (workload, publicKeyPem) =>
            {
                var s = new ObfySettings { Level = ObfuscationLevel.Aggressive };
                s.ApplyLevel();
                s.Level = ObfuscationLevel.Custom;
                s.ConstantEncryption.EnableMbaExpressions = true;
                s.ControlFlow.OutlineMethods = true;
                s.SymbolRenaming.OverloadInduction = true;
                s.Protection.AntiDecompiler.PolymorphicConfusion = true;
                s.Virtualization.Enabled = true;
                s.Virtualization.MaxMethods = 64;
                s.Virtualization.VmInstances = 2;
                if (!OperatingSystem.IsWindows())
                {
                    s.Protection.MethodEncryption = false;
                    s.Protection.AntiDump = false;
                }
                if (!CanSafelyExecuteAntiDebugInProcess())
                    s.Protection.AntiDebug = false;
                if (workload.EnableLicensing && !string.IsNullOrWhiteSpace(publicKeyPem))
                {
                    s.Licensing.Enabled = true;
                    s.Licensing.PublicKeyPem = publicKeyPem;
                    s.Licensing.ProductName = "ObfyBenchmarkPro";
                    s.Licensing.LicenseFileName = "bench.obfylic";
                    s.Licensing.CheckAtEntryPoint = false;
                }
                return s;
            })
    ];

    public async Task<BenchmarkReport> RunAsync(
        string seed = "obfy-benchmark-v2",
        int warmIterations = 25000,
        IReadOnlyList<BenchmarkWorkload>? workloads = null,
        IReadOnlyList<BenchmarkProfileSpec>? profiles = null,
        CancellationToken cancellationToken = default)
    {
        workloads ??= BenchmarkWorkloads.All;
        profiles ??= DefaultProfiles;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"obfy-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var (privPem, pubPem) = ObfyLicenseSigner.GenerateKeyPair(3072);
            var licenseToken = ObfyLicenseSigner.Sign(new ObfyLicensePayload
            {
                Product = "ObfyBenchmarkPro",
                Customer = "Obfy Benchmark Suite",
                Email = "bench@obfy.local",
                IssuedUtc = DateTimeOffset.UtcNow.AddDays(-1),
                ExpiresUtc = DateTimeOffset.UtcNow.AddYears(1),
                Features = ["pro"]
            }, privPem);

            using var container = BuildContainer();
            var obfuscationService = container.Resolve<IObfuscationService>();
            var references = CollectMetadataReferences();

            var results = new List<WorkloadProfileMetrics>();

            foreach (var workload in workloads)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var workloadDir = Path.Combine(tempRoot, workload.Id);
                Directory.CreateDirectory(workloadDir);

                var baselinePath = Path.Combine(workloadDir, $"{workload.Id}.baseline.dll");
                CompileWorkload(workload, baselinePath, references);

                var baselineBytes = new FileInfo(baselinePath).Length;
                var baselineDecompile = DecompileAndAnalyze(baselinePath, workload, references);
                var (baselineVerify, _, baselineWarmUs) = ExecuteAndMeasure(
                    baselinePath, warmIterations, licenseFilePath: null);

                foreach (var profile in profiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var profileDir = Path.Combine(workloadDir, profile.Id);
                    Directory.CreateDirectory(profileDir);
                    var outputPath = Path.Combine(profileDir, $"{workload.Id}.{profile.Id}.dll");
                    string? licensePath = null;
                    if (workload.EnableLicensing && profile.Id == "maximum")
                    {
                        licensePath = Path.Combine(profileDir, "bench.obfylic");
                        await File.WriteAllTextAsync(licensePath, licenseToken, cancellationToken);
                    }

                    double buildTimeMs = 0;
                    var activeLayers = 0;
                    var vmInstances = 0;

                    if (profile.Id == "baseline")
                    {
                        File.Copy(baselinePath, outputPath, overwrite: true);
                    }
                    else
                    {
                        var settings = profile.CreateSettings(workload, pubPem);
                        settings.Reproducible = true;
                        settings.Seed = $"{seed}:{workload.Id}:{profile.Id}";
                        settings.Validate();

                        activeLayers = CountActiveLayers(settings);
                        vmInstances = settings.Virtualization.Enabled ? settings.Virtualization.VmInstances : 0;

                        var sw = Stopwatch.StartNew();
                        var obfResult = await obfuscationService.ObfuscateAsync(
                            baselinePath, outputPath, settings, cancellationToken: cancellationToken);
                        sw.Stop();
                        buildTimeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

                        if (!obfResult.Success)
                        {
                            results.Add(FailedMetric(workload, profile, baselineBytes, buildTimeMs,
                                $"Obfuscation failed: {obfResult.ErrorMessage}"));
                            continue;
                        }
                    }

                    var obfuscatedBytes = new FileInfo(outputPath).Length;
                    var sizeDeltaPct = Math.Round(((double)(obfuscatedBytes - baselineBytes) / baselineBytes) * 100.0, 2);

                    bool functionalPassed;
                    string? errorMessage = null;
                    double coldStartMs = 0;
                    double warmUs = 0;
                    double warmRatio = 1.0;

                    try
                    {
                        var (verifyOutput, coldMs, measuredWarmUs) = ExecuteAndMeasure(
                            outputPath, warmIterations, licensePath);
                        functionalPassed = string.Equals(verifyOutput, baselineVerify, StringComparison.Ordinal);
                        if (!functionalPassed)
                            errorMessage = $"Output mismatch: expected '{baselineVerify}', got '{verifyOutput}'.";
                        coldStartMs = Math.Round(coldMs, 3);
                        warmUs = Math.Round(measuredWarmUs, 4);
                        warmRatio = baselineWarmUs > 0
                            ? Math.Round(measuredWarmUs / baselineWarmUs, 2)
                            : 1.0;
                    }
                    catch (Exception ex)
                    {
                        var root = ex is TargetInvocationException tie && tie.InnerException is not null
                            ? tie.InnerException
                            : ex;
                        functionalPassed = false;
                        errorMessage = $"{root.GetType().Name}: {root.Message}";
                    }

                    var decompile = profile.Id == "baseline"
                        ? baselineDecompile
                        : DecompileAndAnalyze(outputPath, workload, references);

                    var detectedVmCount = vmInstances > 0 ? CountImportedVmTypes(outputPath) : 0;
                    var effectiveVmCount = vmInstances > 0 ? Math.Max(1, detectedVmCount) : 0;

                    var idPct = workload.TrackedIdentifiers.Count == 0
                        ? 100.0
                        : Math.Round((double)decompile.IdentifiersDestroyed / workload.TrackedIdentifiers.Count * 100.0, 1);
                    var secPct = workload.TrackedSecrets.Count == 0
                        ? 100.0
                        : Math.Round((double)decompile.SecretsEliminated / workload.TrackedSecrets.Count * 100.0, 1);
                    var constPct = workload.TrackedConstants.Count == 0
                        ? 100.0
                        : Math.Round((double)decompile.ConstantsEliminated / workload.TrackedConstants.Count * 100.0, 1);

                    var expansionRatio = baselineDecompile.Lines > 0
                        ? Math.Round((double)decompile.Lines / baselineDecompile.Lines, 2)
                        : 1.0;

                    var composite = ComputeCompositeScore(
                        profile.Id == "baseline",
                        idPct,
                        secPct,
                        constPct,
                        decompile.DecompileThrew,
                        decompile.CompileErrors,
                        expansionRatio,
                        decompile.GotoSwitchCount,
                        activeLayers,
                        effectiveVmCount);

                    results.Add(new WorkloadProfileMetrics(
                        WorkloadId: workload.Id,
                        WorkloadName: workload.Name,
                        Category: workload.Category,
                        ProfileId: profile.Id,
                        ProfileName: profile.Name,
                        FunctionalPassed: functionalPassed,
                        ErrorMessage: errorMessage,
                        BuildTimeMs: buildTimeMs,
                        OriginalBytes: baselineBytes,
                        ObfuscatedBytes: obfuscatedBytes,
                        SizeDeltaPercent: sizeDeltaPct,
                        ColdStartMs: coldStartMs,
                        WarmMicrosecondsPerOp: warmUs,
                        WarmOverheadRatio: warmRatio,
                        IdentifiersTotal: workload.TrackedIdentifiers.Count,
                        IdentifiersDestroyed: decompile.IdentifiersDestroyed,
                        IdentifierDestructionPct: idPct,
                        SecretsTotal: workload.TrackedSecrets.Count,
                        SecretsEliminated: decompile.SecretsEliminated,
                        SecretEliminationPct: secPct,
                        ConstantsTotal: workload.TrackedConstants.Count,
                        ConstantsEliminated: decompile.ConstantsEliminated,
                        ConstantEliminationPct: constPct,
                        IlSpyDecompileThrew: decompile.DecompileThrew,
                        IlSpyCompileErrors: decompile.CompileErrors,
                        BaselineIlSpyLines: baselineDecompile.Lines,
                        IlSpyLines: decompile.Lines,
                        CodeExpansionRatio: expansionRatio,
                        GotoSwitchCount: decompile.GotoSwitchCount,
                        ActiveProtectionLayers: activeLayers,
                        VmInstanceCount: effectiveVmCount,
                        CompositeResistanceScore: composite));
                }
            }

            var summaries = profiles.Select(p =>
            {
                var rows = results.Where(r => r.ProfileId == p.Id).ToList();
                return new ProfileSummary(
                    ProfileId: p.Id,
                    ProfileName: p.Name,
                    Description: p.Description,
                    WorkloadsPassed: rows.Count(r => r.FunctionalPassed),
                    WorkloadsTotal: rows.Count,
                    AvgResistanceScore: Math.Round(rows.Average(r => r.CompositeResistanceScore), 1),
                    AvgIdentifierDestructionPct: Math.Round(rows.Average(r => r.IdentifierDestructionPct), 1),
                    AvgSecretEliminationPct: Math.Round(rows.Average(r => r.SecretEliminationPct), 1),
                    AvgConstantEliminationPct: Math.Round(rows.Average(r => r.ConstantEliminationPct), 1),
                    AvgIlSpyCompileErrors: Math.Round(rows.Average(r => r.IlSpyCompileErrors), 1),
                    AvgBuildTimeMs: Math.Round(rows.Average(r => r.BuildTimeMs), 1),
                    AvgSizeDeltaPercent: Math.Round(rows.Average(r => r.SizeDeltaPercent), 1),
                    AvgColdStartMs: Math.Round(rows.Average(r => r.ColdStartMs), 3),
                    AvgWarmOverheadRatio: Math.Round(rows.Average(r => r.WarmOverheadRatio), 2));
            }).ToList();

            var obfyVersion = typeof(ObfySettings).Assembly.GetName().Version?.ToString(3) ?? "2.2.0";
            var ilSpyVersion = typeof(CSharpDecompiler).Assembly.GetName().Version?.ToString(3) ?? "11.2.0";

            return new BenchmarkReport(
                ObfyVersion: obfyVersion,
                DotNetVersion: RuntimeInformation.FrameworkDescription,
                IlSpyVersion: ilSpyVersion,
                OsPlatform: $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})",
                Seed: seed,
                WarmIterations: warmIterations,
                GeneratedUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Summaries: summaries,
                Results: results);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* best effort */ }
        }
    }

    private static double ComputeCompositeScore(
        bool isBaseline,
        double idPct,
        double secPct,
        double constPct,
        bool decompileThrew,
        int compileErrors,
        double expansionRatio,
        int gotoSwitchCount,
        int activeLayers,
        int vmInstanceCount)
    {
        if (isBaseline)
            return 0.0;

        // Weighted 0..100 score:
        // 25% Identifier Destruction + 25% Secret String Elimination + 20% Constant Elimination
        // + 20% Structural Decompiler Destruction (ILSpy errors, CFG goto/switch density, expansion)
        // + 10% Runtime Hardening Depth (layers + multi-VM multiplier)
        var structuralScore = decompileThrew
            ? 100.0
            : Math.Min(100.0,
                Math.Min(45.0, compileErrors * 4.5) +
                Math.Min(35.0, gotoSwitchCount * 1.1) +
                Math.Min(20.0, Math.Max(0.0, expansionRatio - 1.0) * 8.0));

        var runtimeDepthScore = Math.Min(100.0,
            activeLayers * 7.0 +
            (vmInstanceCount >= 2 ? 25.0 : vmInstanceCount == 1 ? 15.0 : 0.0));

        var score =
            (idPct * 0.25) +
            (secPct * 0.25) +
            (constPct * 0.20) +
            (structuralScore * 0.20) +
            (runtimeDepthScore * 0.10);

        return Math.Round(Math.Clamp(score, 0.0, 100.0), 1);
    }

    private static bool CanSafelyExecuteAntiDebugInProcess() =>
        !Debugger.IsAttached &&
        !Debugger.IsLogging() &&
        Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") != "1" &&
        Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") != "1" &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS"));

    private static int CountActiveLayers(ObfySettings s)
    {
        var count = 0;
        if (s.SymbolRenaming.Enabled) count++;
        if (s.SymbolRenaming.OverloadInduction) count++;
        if (s.StringEncryption.Enabled) count++;
        if (s.ConstantEncryption.Enabled) count++;
        if (s.ConstantEncryption.EnableMbaExpressions) count++;
        if (s.ControlFlow.Enabled) count++;
        if (s.ControlFlow.OutlineMethods) count++;
        if (s.Protection.AntiDebug) count++;
        if (s.Protection.AntiDecompiler.Enabled) count++;
        if (s.Protection.AntiTamper.Enabled) count++;
        if (s.Protection.AntiDump) count++;
        if (s.Protection.ReferenceProxy) count++;
        if (s.Protection.MethodEncryption) count++;
        if (s.Virtualization.Enabled) count++;
        if (s.Licensing.Enabled) count++;
        return count;
    }

    private static int CountImportedVmTypes(string assemblyPath)
    {
        try
        {
            using var module = ModuleDefMD.Load(File.ReadAllBytes(assemblyPath));
            var count = 0;
            foreach (var t in module.Types)
            {
                // Imported VM types carry a static interpreter entry method with signature (Int32, Object[]) -> Object
                // and a large switch dispatch body.
                if (t.Methods.Any(m =>
                        m.IsStatic &&
                        m.HasBody &&
                        m.Body.Instructions.Count > 100 &&
                        m.MethodSig?.Params.Count == 2 &&
                        m.MethodSig.Params[0].ElementType == ElementType.I4 &&
                        m.MethodSig.Params[1].FullName == "System.Object[]" &&
                        m.MethodSig.RetType.FullName == "System.Object"))
                {
                    count++;
                }
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }

    private static (string VerifyOutput, double ColdStartMs, double WarmUsPerOp) ExecuteAndMeasure(
        string assemblyPath,
        int warmIterations,
        string? licenseFilePath)
    {
        var prevEnv = Environment.GetEnvironmentVariable("OBFY_LICENSE_PATH");
        if (!string.IsNullOrEmpty(licenseFilePath))
            Environment.SetEnvironmentVariable("OBFY_LICENSE_PATH", licenseFilePath);

        try
        {
            var coldSw = Stopwatch.StartNew();
            var alc = new CollectibleBenchAlc(assemblyPath);
            try
            {
                var asm = alc.LoadFromAssemblyPath(assemblyPath);
                var entryType = asm.GetTypes().FirstOrDefault(t => t.Name == "BenchmarkEntry")
                    ?? throw new InvalidOperationException("BenchmarkEntry type not found.");
                var runMethod = entryType.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
                    ?? throw new InvalidOperationException("BenchmarkEntry.Run not found.");
                var hotLoopMethod = entryType.GetMethod("HotLoop", BindingFlags.Public | BindingFlags.Static)
                    ?? throw new InvalidOperationException("BenchmarkEntry.HotLoop not found.");

                var verifyOutput = (string)(runMethod.Invoke(null, null) ?? string.Empty);
                coldSw.Stop();
                var coldMs = coldSw.Elapsed.TotalMilliseconds;

                // JIT warmup
                _ = hotLoopMethod.Invoke(null, [Math.Min(200, warmIterations)]);

                var warmSw = Stopwatch.StartNew();
                var checksum = (long)(hotLoopMethod.Invoke(null, [warmIterations]) ?? 0L);
                warmSw.Stop();
                GC.KeepAlive(checksum);

                var warmUsPerOp = (warmSw.Elapsed.TotalMilliseconds * 1000.0) / Math.Max(1, warmIterations);
                return (verifyOutput, coldMs, warmUsPerOp);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("OBFY_LICENSE_PATH", prevEnv);
        }
    }

    private sealed record DecompileAnalysis(
        bool DecompileThrew,
        int CompileErrors,
        int Lines,
        int GotoSwitchCount,
        int IdentifiersDestroyed,
        int SecretsEliminated,
        int ConstantsEliminated);

    private static DecompileAnalysis DecompileAndAnalyze(
        string assemblyPath,
        BenchmarkWorkload workload,
        IReadOnlyList<MetadataReference> references)
    {
        string csharp;
        var threw = false;
        try
        {
            var settings = new DecompilerSettings(ICSharpCode.Decompiler.CSharp.LanguageVersion.Latest)
            {
                ThrowOnAssemblyResolveErrors = false
            };
            var decompiler = new CSharpDecompiler(assemblyPath, settings);
            csharp = decompiler.DecompileWholeModuleAsString();
        }
        catch
        {
            threw = true;
            csharp = string.Empty;
        }

        // Also inspect raw metadata & IL via dnlib so we check BOTH metadata and ILSpy output.
        var metadataNames = new HashSet<string>(StringComparer.Ordinal);
        var rawUserStrings = new List<string>();
        var rawIntConstants = new HashSet<int>();
        try
        {
            using var mod = ModuleDefMD.Load(File.ReadAllBytes(assemblyPath));
            foreach (var t in mod.GetTypes())
            {
                metadataNames.Add(t.Name.String);
                foreach (var f in t.Fields)
                    metadataNames.Add(f.Name.String);
                foreach (var m in t.Methods)
                {
                    metadataNames.Add(m.Name.String);
                    if (!m.HasBody)
                        continue;
                    foreach (var instr in m.Body.Instructions)
                    {
                        if (instr.OpCode.Code == dnlib.DotNet.Emit.Code.Ldstr && instr.Operand is string s)
                            rawUserStrings.Add(s);
                        else if (instr.IsLdcI4())
                            rawIntConstants.Add(instr.GetLdcI4Value());
                    }
                }
            }
        }
        catch
        {
            // Corrupted/hardened metadata counts toward resistance.
        }

        var idsDestroyed = 0;
        foreach (var id in workload.TrackedIdentifiers)
        {
            var inMeta = metadataNames.Any(n => n.Equals(id, StringComparison.Ordinal) ||
                                                n.StartsWith(id + "`", StringComparison.Ordinal));
            var inCsharp = !threw && Regex.IsMatch(csharp, $@"\b{Regex.Escape(id)}\b");
            if (!inMeta && !inCsharp)
                idsDestroyed++;
        }

        var secretsEliminated = 0;
        foreach (var secret in workload.TrackedSecrets)
        {
            var inIl = rawUserStrings.Any(s => s.Contains(secret, StringComparison.Ordinal));
            var inCsharp = !threw && csharp.Contains(secret, StringComparison.Ordinal);
            if (!inIl && !inCsharp)
                secretsEliminated++;
        }

        var constsEliminated = 0;
        foreach (var c in workload.TrackedConstants)
        {
            var inIl = rawIntConstants.Contains(c);
            var decStr = c.ToString();
            var hexStr = "0x" + c.ToString("X");
            var hexLower = "0x" + c.ToString("x");
            var inCsharp = !threw && (csharp.Contains(decStr, StringComparison.Ordinal) ||
                                      csharp.Contains(hexStr, StringComparison.OrdinalIgnoreCase) ||
                                      csharp.Contains(hexLower, StringComparison.OrdinalIgnoreCase));
            if (!inIl && !inCsharp)
                constsEliminated++;
        }

        var compileErrors = 0;
        var lines = 0;
        var gotoSwitch = 0;

        if (!threw)
        {
            lines = csharp.Split('\n').Length;
            gotoSwitch = GotoSwitchRegex.Matches(csharp).Count;

            var tree = CSharpSyntaxTree.ParseText(csharp, new CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview));
            var comp = CSharpCompilation.Create(
                "RecompileProbe",
                [tree],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            compileErrors = comp.GetDiagnostics().Count(d => d.Severity == DiagnosticSeverity.Error);
        }

        return new DecompileAnalysis(
            DecompileThrew: threw,
            CompileErrors: compileErrors,
            Lines: lines,
            GotoSwitchCount: gotoSwitch,
            IdentifiersDestroyed: idsDestroyed,
            SecretsEliminated: secretsEliminated,
            ConstantsEliminated: constsEliminated);
    }

    private static void CompileWorkload(
        BenchmarkWorkload workload,
        string outputPath,
        IReadOnlyList<MetadataReference> references)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            workload.SourceCode,
            new CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest));

        var compilation = CSharpCompilation.Create(
            $"ObfyBench_{workload.Id.Replace('-', '_')}",
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithOptimizationLevel(OptimizationLevel.Release));

        var emit = compilation.Emit(outputPath);
        if (!emit.Success)
        {
            var errs = string.Join(Environment.NewLine,
                emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
            throw new InvalidOperationException($"Failed to compile benchmark workload '{workload.Id}':{Environment.NewLine}{errs}");
        }
    }

    private static IReadOnlyList<MetadataReference> CollectMetadataReferences()
    {
        var refs = new List<MetadataReference>();
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(path) && seen.Add(path))
                refs.Add(MetadataReference.CreateFromFile(path));
        }

        var attrPath = typeof(ObfyKeepAttribute).Assembly.Location;
        if (!string.IsNullOrEmpty(attrPath) && File.Exists(attrPath) && seen.Add(attrPath))
            refs.Add(MetadataReference.CreateFromFile(attrPath));

        return refs;
    }

    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance<ILoggerFactory>(NullLoggerFactory.Instance).SingleInstance();
        builder.RegisterGeneric(typeof(Logger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }

    private static WorkloadProfileMetrics FailedMetric(
        BenchmarkWorkload workload,
        BenchmarkProfileSpec profile,
        long baselineBytes,
        double buildTimeMs,
        string error) =>
        new(
            WorkloadId: workload.Id,
            WorkloadName: workload.Name,
            Category: workload.Category,
            ProfileId: profile.Id,
            ProfileName: profile.Name,
            FunctionalPassed: false,
            ErrorMessage: error,
            BuildTimeMs: buildTimeMs,
            OriginalBytes: baselineBytes,
            ObfuscatedBytes: 0,
            SizeDeltaPercent: 0,
            ColdStartMs: 0,
            WarmMicrosecondsPerOp: 0,
            WarmOverheadRatio: 0,
            IdentifiersTotal: workload.TrackedIdentifiers.Count,
            IdentifiersDestroyed: 0,
            IdentifierDestructionPct: 0,
            SecretsTotal: workload.TrackedSecrets.Count,
            SecretsEliminated: 0,
            SecretEliminationPct: 0,
            ConstantsTotal: workload.TrackedConstants.Count,
            ConstantsEliminated: 0,
            ConstantEliminationPct: 0,
            IlSpyDecompileThrew: false,
            IlSpyCompileErrors: 0,
            BaselineIlSpyLines: 0,
            IlSpyLines: 0,
            CodeExpansionRatio: 0,
            GotoSwitchCount: 0,
            ActiveProtectionLayers: 0,
            VmInstanceCount: 0,
            CompositeResistanceScore: 0);

    private sealed class CollectibleBenchAlc : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public CollectibleBenchAlc(string mainAssemblyPath)
            : base(isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is not null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
