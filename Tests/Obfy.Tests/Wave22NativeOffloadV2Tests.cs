using System.Reflection;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.NativeOffload;
using Obfy.Core.Services;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Wave 22 (BEST-06): NativeOffload v2 verifying unmanaged pointer parameters (<c>byte*</c>, <c>int*</c>),
/// pinned managed <c>ref</c>/<c>out</c> parameters, indirect loads/stores (<c>ldind.*</c>/<c>stind.*</c>),
/// and address-of local/arg (<c>ldloca</c>/<c>ldarga</c>) across Win64, SysV AMD64, and ARM64 ABIs.
/// </summary>
public sealed class Wave22NativeOffloadV2Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-wave22-native-{Guid.NewGuid():N}");

    public Wave22NativeOffloadV2Tests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task NativeOffloadV2_CompilesPointersRefOutAndLdlocaToAllThreeAbis_AndExecutesNatively()
    {
        const string source = """
            using System;

            namespace NativeV2Fixture;

            public static class NativeKernels
            {
                public static void UpdatePair(ref int a, ref long b, out double scaled)
                {
                    int orig = a;
                    a = unchecked((orig * 3) + 7);
                    b = unchecked(b + (long)orig * 100L);
                    scaled = (double)a * 0.5 + (double)b * 0.25;
                }

                public static unsafe int XorAndSumBytes(byte* ptr, int len, byte key)
                {
                    int sum = 0;
                    for (int i = 0; i < len; i++)
                    {
                        byte v = (byte)(ptr[i] ^ key);
                        ptr[i] = v;
                        sum += v;
                    }
                    return sum;
                }

                public static unsafe long SumAndScaleInts(int* ptr, int count, int factor)
                {
                    long total = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int updated = unchecked(ptr[i] * factor + i);
                        ptr[i] = updated;
                        total += updated;
                    }
                    return total;
                }

                public static unsafe int LocalAddressRoundTrip(int x)
                {
                    int acc = x + 11;
                    int* p = &acc;
                    *p = unchecked((*p * 5) ^ 0x33);
                    return acc;
                }

                public static unsafe string RunAllChecks()
                {
                    int a = 12;
                    long b = 200;
                    UpdatePair(ref a, ref b, out double scaled);

                    byte* bytes = stackalloc byte[4];
                    bytes[0] = 0x10; bytes[1] = 0x21; bytes[2] = 0x32; bytes[3] = 0x43;
                    int byteSum = XorAndSumBytes(bytes, 4, 0x5A);

                    int* ints = stackalloc int[4];
                    ints[0] = 3; ints[1] = 5; ints[2] = 7; ints[3] = 9;
                    long intSum = SumAndScaleInts(ints, 4, 4);

                    int locRt = LocalAddressRoundTrip(17);

                    return $"{a}|{b}|{scaled:F2}|{byteSum}|{bytes[0]},{bytes[3]}|{intSum}|{ints[0]},{ints[3]}|{locRt}";
                }
            }
            """;

        var inputDll = CompileUnsafe(source, "NativeV2Fixture.dll");
        var outputDll = Path.Combine(_tempDir, "NativeV2Fixture.obf.dll");

        // 1. Verify all 4 target kernels compile cleanly to Win64, SysV AMD64, AND ARM64.
        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(inputDll)))
        {
            var kernels = mod.Find("NativeV2Fixture.NativeKernels", false)!;
            foreach (var name in new[] { "UpdatePair", "XorAndSumBytes", "SumAndScaleInts", "LocalAddressRoundTrip" })
            {
                var m = kernels.FindMethod(name)!;
                IlToX64Compiler.TryVerify(m, mod, out var plan, out var skipReason).ShouldBeTrue($"{name}: {skipReason}");
                IlToX64Compiler.Emit(plan!, NativeAbi.Win64).Length.ShouldBeGreaterThan(8);
                IlToX64Compiler.Emit(plan!, NativeAbi.SysVAmd64).Length.ShouldBeGreaterThan(8);
                IlToArm64Compiler.Emit(plan!).Length.ShouldBeGreaterThan(8);
            }
        }

        // 2. Run full NativeOffloadObfuscator pass.
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = "wave22-native-v2"
        };
        settings.SymbolRenaming.Enabled = false;
        settings.StringEncryption.Enabled = false;
        settings.ControlFlow.Enabled = false;
        settings.Protection.NativeOffload = true;
        settings.Protection.NativeOffloadAbi = NativeOffloadAbi.All;

        using var container = BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // 3. Verify all 4 methods were rewritten as unmanaged calli stubs (with pinned locals for UpdatePair).
        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(outputDll)))
        {
            var kernels = mod.Find("NativeV2Fixture.NativeKernels", false)!;
            foreach (var name in new[] { "UpdatePair", "XorAndSumBytes", "SumAndScaleInts", "LocalAddressRoundTrip" })
            {
                var m = kernels.FindMethod(name)!;
                m.Body.Instructions.Any(i => i.OpCode.Code == Code.Calli)
                    .ShouldBeTrue($"{name} should be offloaded to native calli stub");
            }

            var updatePair = kernels.FindMethod("UpdatePair")!;
            updatePair.Body.Variables.Count(v => v.Type is PinnedSig).ShouldBe(3);
        }

        // 4. Execute live baseline vs. native-offloaded output on this CPU!
        var expected = InvokeRunAllChecks(inputDll);
        var actual = InvokeRunAllChecks(outputDll);
        actual.ShouldBe(expected);
    }

    private string CompileUnsafe(string source, string fileName)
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
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
                .WithOptimizationLevel(OptimizationLevel.Release));

        var emit = comp.Emit(outputPath);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics));
        return outputPath;
    }

    private static string InvokeRunAllChecks(string dllPath)
    {
        var alc = new AssemblyLoadContext("w22-native", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(dllPath);
            var type = asm.GetType("NativeV2Fixture.NativeKernels")!;
            var method = type.GetMethod("RunAllChecks", BindingFlags.Public | BindingFlags.Static)!;
            return (string)method.Invoke(null, null)!;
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
