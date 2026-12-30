using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Benchmarks;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Virtualization;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Wave 20: Polymorphic Multi-VM (<c>ObfyVM v2</c>, <c>vmInstances: 1..4</c>),
/// polymorphic 5-family anti-deobfuscator hardening, and the public reproducible
/// Decompiler-Resistance &amp; Performance Benchmark Suite.
/// </summary>
public sealed class Wave20PolymorphicVmAndBenchmarksTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-wave20-{Guid.NewGuid():N}");

    public Wave20PolymorphicVmAndBenchmarksTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void VmSeed_DeriveInstanceSeed_ProducesIndependentSeedsPerInstance()
    {
        var baseSeed = new byte[32];
        for (var i = 0; i < 32; i++) baseSeed[i] = (byte)(i * 7 + 1);

        var s0 = VmSeed.DeriveInstanceSeed(baseSeed, 0);
        var s1 = VmSeed.DeriveInstanceSeed(baseSeed, 1);
        var s2 = VmSeed.DeriveInstanceSeed(baseSeed, 2);
        var s3 = VmSeed.DeriveInstanceSeed(baseSeed, 3);

        s0.Length.ShouldBe(32);
        s0.ShouldNotBe(baseSeed);
        s0.ShouldNotBe(s1);
        s1.ShouldNotBe(s2);
        s2.ShouldNotBe(s3);
        s0.ShouldBe(VmSeed.DeriveInstanceSeed(baseSeed, 0));

        // Independent seeds yield distinct opcode permutations and XOR keys.
        VmSeed.CreateOpMap(s0).ShouldNotBe(VmSeed.CreateOpMap(s1));
        VmSeed.CreateXorKey(s0).ShouldNotBe(VmSeed.CreateXorKey(s1));
        VmSeed.CreateHandlerPermutation(s0).ShouldNotBe(VmSeed.CreateHandlerPermutation(s1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void VirtualizationSettings_VmInstancesOutOfRange_FailsValidation(int invalidInstances)
    {
        var settings = new ObfySettings();
        settings.Virtualization.VmInstances = invalidInstances;
        Should.Throw<ValidationException>(() => settings.Validate());
    }

    [Fact]
    public async Task MultiVm_PartitionsMethodsAcrossThreeIndependentVmTypes_ExecutesCrossVmCalls_AndIsReproducible()
    {
        const string source = """
            using System;

            namespace MultiVmFixture;

            public static class Pipeline
            {
                public static int StepA(int x) => unchecked((x * 13) + 7);
                public static int StepB(int x) => unchecked((StepA(x) ^ 0x5A5A) + 19);
                public static int StepC(int x) => unchecked((StepB(x) * 3) - 11);
                public static int StepD(int x) => unchecked(StepC(x) + StepA(x + 2));
                public static int StepE(int x) => unchecked(StepD(x) ^ StepB(x - 1));
                public static int RunAll(int x) => unchecked(StepE(x) + StepC(x + 5) + StepD(x - 3));
            }
            """;

        var inputDll = Compile(source, "MultiVmFixture.dll");
        var out1 = Path.Combine(_tempDir, "multi-vm-1.dll");
        var out2 = Path.Combine(_tempDir, "multi-vm-2.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = "wave20-multivm-seed"
        };
        settings.SymbolRenaming.Enabled = false;
        settings.StringEncryption.Enabled = false;
        settings.ControlFlow.Enabled = false;
        settings.Virtualization.Enabled = true;
        settings.Virtualization.MaxMethods = 32;
        settings.Virtualization.VmInstances = 3;

        using var container = BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var r1 = await service.ObfuscateAsync(inputDll, out1, settings);
        r1.Success.ShouldBeTrue(r1.ErrorMessage);

        var r2 = await service.ObfuscateAsync(inputDll, out2, settings);
        r2.Success.ShouldBeTrue(r2.ErrorMessage);

        // 1. Byte-identical deterministic build across all 3 VM instances.
        File.ReadAllBytes(out1).ShouldBe(File.ReadAllBytes(out2));

        // 2. Verify 3 distinct VM interpreter types were imported, each with distinct RVA bytecode/key blobs,
        //    and stubs target all 3!
        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(out1)))
        {
            var vmTypes = mod.Types
                .Where(t => t.Namespace.String.StartsWith("Obfy.Runtime", StringComparison.Ordinal) &&
                            t.Name.String == "Vm")
                .ToList();
            vmTypes.Count.ShouldBe(3, "Expected 3 independent VM interpreter types");

            // Each VM instance must carry its own distinct masked opcode map & XOR key RVA data.
            var opMapBlobs = vmTypes
                .Select(vt => vt.Fields.First(f =>
                    f.InitialValue is { Length: > 0 } &&
                    f.Name.String.Contains("opMap", StringComparison.OrdinalIgnoreCase)).InitialValue)
                .Select(Convert.ToHexString)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            opMapBlobs.Count.ShouldBe(3, "Each VM instance must have an independent opcode permutation table");

            var pipeline = mod.Find("MultiVmFixture.Pipeline", false)!;
            var calledVmTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in pipeline.Methods.Where(m => m.HasBody))
            {
                foreach (var instr in m.Body.Instructions)
                {
                    if (instr.OpCode.Code == Code.Call &&
                        instr.Operand is IMethod target &&
                        target.Name == "Run" &&
                        target.DeclaringType.FullName.StartsWith("Obfy.Runtime", StringComparison.Ordinal))
                    {
                        calledVmTypes.Add(target.DeclaringType.FullName);
                    }
                }
            }

            calledVmTypes.Count.ShouldBe(3, "Methods should be partitioned across all 3 distinct VM instances");
        }

        // 3. Execute live baseline vs. 3-VM output across diverse inputs (including cross-VM call chains).
        var expected = InvokeStaticInt(inputDll, "MultiVmFixture.Pipeline", "RunAll", 42);
        var actual = InvokeStaticInt(out1, "MultiVmFixture.Pipeline", "RunAll", 42);
        actual.ShouldBe(expected);

        var expectedNeg = InvokeStaticInt(inputDll, "MultiVmFixture.Pipeline", "RunAll", -991);
        var actualNeg = InvokeStaticInt(out1, "MultiVmFixture.Pipeline", "RunAll", -991);
        actualNeg.ShouldBe(expectedNeg);
    }

    [Fact]
    public async Task PolymorphicAntiDecompiler_DiversifiesPredicateFamilies_AndHandlesAllInt32Edges()
    {
        const string source = """
            using System;

            namespace PolyAntiDecFixture;

            public static class GuardedOps
            {
                public static int M0(int x) { int a = x + 1; int b = a * 3; return unchecked(b ^ 7); }
                public static int M1(int x) { int a = x - 2; int b = a * 5; return unchecked(b ^ 11); }
                public static int M2(int x) { int a = x + 3; int b = a * 7; return unchecked(b ^ 13); }
                public static int M3(int x) { int a = x - 4; int b = a * 9; return unchecked(b ^ 17); }
                public static int M4(int x) { int a = x + 5; int b = a * 11; return unchecked(b ^ 19); }
                public static int M5(int x) { int a = x - 6; int b = a * 13; return unchecked(b ^ 23); }
                public static int M6(int x) { int a = x + 7; int b = a * 15; return unchecked(b ^ 29); }
                public static int M7(int x) { int a = x - 8; int b = a * 17; return unchecked(b ^ 31); }
                public static int M8(int x) { int a = x + 9; int b = a * 19; return unchecked(b ^ 37); }
                public static int M9(int x) { int a = x - 10; int b = a * 21; return unchecked(b ^ 41); }
                public static int RunEdgeSweep()
                {
                    int[] edges = [int.MinValue, int.MinValue + 1, -65537, -1, 0, 1, 2, 3, 42, 65535, int.MaxValue - 1, int.MaxValue];
                    int acc = 0;
                    foreach (int e in edges)
                    {
                        acc = unchecked(acc ^ M0(e) ^ M1(e) ^ M2(e) ^ M3(e) ^ M4(e) ^ M5(e) ^ M6(e) ^ M7(e) ^ M8(e) ^ M9(e));
                    }
                    return acc;
                }
            }
            """;

        var inputDll = Compile(source, "PolyAntiDecFixture.dll");
        var out1 = Path.Combine(_tempDir, "poly-ad-1.dll");
        var out2 = Path.Combine(_tempDir, "poly-ad-2.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = "wave20-poly-ad-seed"
        };
        settings.SymbolRenaming.Enabled = false;
        settings.StringEncryption.Enabled = false;
        settings.ControlFlow.Enabled = false;
        settings.Protection.AntiDecompiler.Enabled = true;
        settings.Protection.AntiDecompiler.PolymorphicConfusion = true;
        settings.Protection.AntiDecompiler.InjectJunkTypes = false;
        settings.Protection.AntiDecompiler.AddDecoyAttributes = false;

        using var container = BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var r1 = await service.ObfuscateAsync(inputDll, out1, settings);
        r1.Success.ShouldBeTrue(r1.ErrorMessage);
        var r2 = await service.ObfuscateAsync(inputDll, out2, settings);
        r2.Success.ShouldBeTrue(r2.ErrorMessage);

        // Deterministic reproducible output
        File.ReadAllBytes(out1).ShouldBe(File.ReadAllBytes(out2));

        // Verify polymorphic diversity: distinct opcode fingerprint sequences before first Brtrue across M0..M9
        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(out1)))
        {
            var type = mod.Find("PolyAntiDecFixture.GuardedOps", false)!;
            var predicateSignatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in type.Methods.Where(m => m.Name.String.StartsWith("M", StringComparison.Ordinal)))
            {
                m.Body.ExceptionHandlers.Count.ShouldBe(1);
                m.Body.ExceptionHandlers[0].HandlerType.ShouldBe(ExceptionHandlerType.Filter);
                var sig = string.Join(",", m.Body.Instructions
                    .TakeWhile(i => i.OpCode.Code != Code.Brtrue && i.OpCode.Code != Code.Brtrue_S)
                    .Select(i => i.OpCode.Code.ToString()));
                predicateSignatures.Add(sig);
            }

            predicateSignatures.Count.ShouldBeGreaterThanOrEqualTo(3,
                "PolymorphicConfusion must emit multiple distinct opaque-predicate families across methods");
        }

        // Verify 100% behavioral correctness across all Int32 boundary edge cases (MinValue, -1, 0, 1, MaxValue)
        var expected = InvokeStaticNoArgsInt(inputDll, "PolyAntiDecFixture.GuardedOps", "RunEdgeSweep");
        var actual = InvokeStaticNoArgsInt(out1, "PolyAntiDecFixture.GuardedOps", "RunEdgeSweep");
        actual.ShouldBe(expected);
    }

    [Fact]
    public async Task BenchmarkSuite_RunsAllWorkloadsAndTiers_WithFullCorrectnessAndMonotonicResistance()
    {
        var runner = new BenchmarkRunner();
        var report = await runner.RunAsync(seed: "wave20-bench-test", warmIterations: 400);

        report.Results.Count.ShouldBe(BenchmarkWorkloads.All.Count * BenchmarkRunner.DefaultProfiles.Count);
        foreach (var r in report.Results)
        {
            r.FunctionalPassed.ShouldBeTrue($"{r.WorkloadName} [{r.ProfileName}] failed: {r.ErrorMessage}");
        }

        var byId = report.Summaries.ToDictionary(s => s.ProfileId);
        byId["baseline"].AvgResistanceScore.ShouldBe(0.0);
        byId["low"].AvgResistanceScore.ShouldBeGreaterThan(byId["baseline"].AvgResistanceScore);
        byId["standard"].AvgResistanceScore.ShouldBeGreaterThan(byId["low"].AvgResistanceScore);
        byId["high"].AvgResistanceScore.ShouldBeGreaterThan(byId["standard"].AvgResistanceScore);
        byId["maximum"].AvgResistanceScore.ShouldBeGreaterThanOrEqualTo(byId["high"].AvgResistanceScore);
        byId["maximum"].AvgResistanceScore.ShouldBeGreaterThanOrEqualTo(85.0);
        byId["maximum"].AvgSecretEliminationPct.ShouldBe(100.0);

        var outDir = Path.Combine(_tempDir, "bench-out");
        await BenchmarkReportWriter.WriteAllAsync(report, outDir);

        var jsonText = await File.ReadAllTextAsync(Path.Combine(outDir, "Benchmark-Results.json"));
        using var doc = JsonDocument.Parse(jsonText);
        doc.RootElement.GetProperty("summaries").GetArrayLength().ShouldBe(5);

        var md = await File.ReadAllTextAsync(Path.Combine(outDir, "Benchmark-Report.md"));
        md.ShouldContain("ObfyVM v2 Multi-VM");

        var html = await File.ReadAllTextAsync(Path.Combine(outDir, "Benchmark-Report.html"));
        html.ShouldContain("Obfy");
        html.ShouldContain("filterTier");
    }

    private string Compile(string source, string fileName)
    {
        var outputPath = Path.Combine(_tempDir, fileName);
        var refs = new List<MetadataReference>();
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty;
        foreach (var p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(p))
                refs.Add(MetadataReference.CreateFromFile(p));
        }

        var comp = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(fileName),
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithOptimizationLevel(OptimizationLevel.Release));

        var emit = comp.Emit(outputPath);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics));
        return outputPath;
    }

    private static int InvokeStaticInt(string dllPath, string typeName, string methodName, int arg)
    {
        var alc = new AssemblyLoadContext("w20-int", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(dllPath);
            var type = asm.GetType(typeName)!;
            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;
            return (int)method.Invoke(null, [arg])!;
        }
        finally
        {
            alc.Unload();
        }
    }

    private static int InvokeStaticNoArgsInt(string dllPath, string typeName, string methodName)
    {
        var alc = new AssemblyLoadContext("w20-noarg", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(dllPath);
            var type = asm.GetType(typeName)!;
            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;
            return (int)method.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance<ILoggerFactory>(NullLoggerFactory.Instance).SingleInstance();
        builder.RegisterGeneric(typeof(Logger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }
}
