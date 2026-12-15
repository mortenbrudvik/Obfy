using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave3OutliningAndStegWatermarkTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave3d");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region Helpers

    private string CompileAssembly(
        string source,
        string assemblyName,
        OptimizationLevel optimizationLevel = OptimizationLevel.Debug)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: optimizationLevel,
                nullableContextOptions: NullableContextOptions.Enable));

        var path = Path.Combine(_dir, assemblyName + ".dll");
        using var fs = File.Create(path);
        var emit = compilation.Emit(fs);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static T WithLoadedAssembly<T>(string path, Func<Assembly, T> body)
    {
        var alc = new AssemblyLoadContext($"wave3d-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            return body(alc.LoadFromAssemblyPath(path));
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region Settings, Clone, ApplyLevel & DiffersFromPreset

    [Fact]
    public void Settings_Wave3DFlags_DefaultToFalse_CloneCleanly_AndRespectPresetContracts()
    {
        var defaults = new ObfySettings();
        defaults.ControlFlow.OutlineMethods.ShouldBeFalse();
        defaults.Watermark.Steganographic.ShouldBeFalse();

        var custom = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ControlFlow = { Enabled = true, OutlineMethods = true },
            Watermark = { Enabled = true, Id = "cust-42", Steganographic = true }
        };

        var clone = custom.Clone();
        clone.ControlFlow.OutlineMethods.ShouldBeTrue();
        clone.Watermark.Steganographic.ShouldBeTrue();
        clone.ShouldNotBeSameAs(custom);
        clone.ControlFlow.ShouldNotBeSameAs(custom.ControlFlow);
        clone.Watermark.ShouldNotBeSameAs(custom.Watermark);

        // Custom ApplyLevel preserves both flags.
        clone.ApplyLevel();
        clone.ControlFlow.OutlineMethods.ShouldBeTrue();
        clone.Watermark.Steganographic.ShouldBeTrue();

        // Preset ApplyLevel resets ControlFlow.OutlineMethods, while Watermark.Steganographic stays level-independent.
        foreach (var preset in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var copy = custom.Clone();
            copy.Level = preset;
            copy.ApplyLevel();

            copy.ControlFlow.OutlineMethods.ShouldBeFalse($"preset {preset}");
            copy.Watermark.Steganographic.ShouldBeTrue($"watermark must stay level-independent under {preset}");
            copy.Watermark.Enabled.ShouldBeTrue();
            copy.Watermark.Id.ShouldBe("cust-42");
        }

        // Original remains untouched.
        custom.ControlFlow.OutlineMethods.ShouldBeTrue();
        custom.Watermark.Steganographic.ShouldBeTrue();
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("aggressive")]
    public void ObfyConfigLoader_Wave3DFlags_DiffersFromPresetForOutlineMethods_AndIsLevelIndependentForSteganographic(
        string level)
    {
        var outlineJson = $$"""{ "level": "{{level}}", "controlFlow": { "outlineMethods": true } }""";
        var outlineLoaded = ObfyConfigLoader.LoadFromJson(outlineJson);
        outlineLoaded.UnknownKeys.ShouldBeEmpty();
        outlineLoaded.Settings.ControlFlow.OutlineMethods.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(outlineLoaded.Settings).ShouldBeTrue();

        var stegJson = $$"""{ "level": "{{level}}", "watermark": { "enabled": true, "id": "wm-77", "steganographic": true } }""";
        var stegLoaded = ObfyConfigLoader.LoadFromJson(stegJson);
        stegLoaded.UnknownKeys.ShouldBeEmpty();
        stegLoaded.Settings.Watermark.Steganographic.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(stegLoaded.Settings).ShouldBeFalse();
    }

    #endregion

    #region OBF-035: [NoInlining] Method Outlining & Encoded Call Trampolines

    [Fact]
    public async Task OutlineMethods_EmitsNoInliningStaticHelpers_XorEncodesInt32Args_AndHandlesRefLocalWrites()
    {
        const string source = """
            public class OutlinedService
            {
                private int _bias;

                public OutlinedService(int bias) => _bias = bias;

                private int MixBias(int value) => value ^ (_bias * 3);

                public static int StaticCompute(int a, int b)
                {
                    int acc = (a * 7) + 11;
                    if ((acc & 1) == 0)
                    {
                        acc = (acc ^ b) + (a - b);
                    }
                    acc = (acc << 2) ^ (b * 5);
                    return acc + a;
                }

                public int InstanceCompute(int x, int y)
                {
                    int acc = MixBias(x + _bias);
                    for (int i = 0; i < y; i++)
                    {
                        acc += (i * 3) ^ x;
                    }
                    return acc;
                }

                public static string AccumulateTextAndNumbers(int count, string prefix)
                {
                    string result = prefix + ":";
                    int total = 0;
                    for (int i = 1; i <= count; i++)
                    {
                        total += i * 2;
                        result += i.ToString();
                    }
                    return result + "=" + total;
                }
            }
            """;

        var inputPath = CompileAssembly(source, "OutlineInspect", OptimizationLevel.Release);
        var outputPath = Path.Combine(_dir, "OutlineInspect.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 0; // Isolate outlining to inspect the exact trampoline and helper IL.
        settings.ControlFlow.OutlineMethods = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBeGreaterThanOrEqualTo(3);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var svcType = obfModule.Types.Single(t => t.Name == "OutlinedService");
            var helpers = svcType.Methods
                .Where(m => m.Name.String.StartsWith("<ObfyOutline>", StringComparison.Ordinal))
                .ToList();
            helpers.Count.ShouldBeGreaterThanOrEqualTo(3);

            foreach (var helper in helpers)
            {
                helper.IsPrivate.ShouldBeTrue();
                helper.IsStatic.ShouldBeTrue();
                helper.IsNoInlining.ShouldBeTrue();
                helper.MethodSig.RetType.ElementType.ShouldBe(ElementType.Void);
            }

            // StaticCompute takes Int32 parameters by value (XOR-encoded) and writes acc by ref (ByRefSig via ldloca).
            var staticCompute = svcType.FindMethod("StaticCompute")!;
            var staticCall = staticCompute.Body.Instructions.Single(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is MethodDef md &&
                md.Name.String.StartsWith("<ObfyOutline>", StringComparison.Ordinal));
            var staticHelper = (MethodDef)staticCall.Operand!;

            staticHelper.MethodSig.Params.Count(p => p.ElementType == ElementType.I4).ShouldBeGreaterThanOrEqualTo(2);
            staticHelper.MethodSig.Params.ShouldContain(p => p.ElementType == ElementType.ByRef);

            // Call site pushes ldloca for written local(s) and XOR masks for Int32 args.
            staticCompute.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldloca || i.OpCode == OpCodes.Ldloca_S);
            var callXorKeys = ExtractXorMaskConstants(staticCompute.Body.Instructions);
            callXorKeys.Count.ShouldBeGreaterThanOrEqualTo(2);

            // Inside the [NoInlining] helper, matching CSPRNG keys decode the Int32 args via ldarg; ldc.i4 key; xor; starg.
            var helperXorKeys = ExtractDecodedParamXorKeys(staticHelper);
            helperXorKeys.Count.ShouldBe(callXorKeys.Count);
            foreach (var k in callXorKeys)
            {
                k.ShouldNotBe(0);
                helperXorKeys.ShouldContain(k);
            }

            // InstanceCompute helper accesses private _bias and MixBias directly on OutlinedService.
            var instanceCompute = svcType.FindMethod("InstanceCompute")!;
            instanceCompute.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is MethodDef md &&
                md.Name.String.StartsWith("<ObfyOutline>", StringComparison.Ordinal)).ShouldBeTrue();
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var svcType = asm.GetType("OutlinedService")!;
            var staticMethod = svcType.GetMethod("StaticCompute")!;
            foreach (var (a, b) in new[] { (3, 7), (-5, 19), (0, 0), (1234, -99) })
            {
                int expected = (a * 7) + 11;
                if ((expected & 1) == 0)
                {
                    expected = (expected ^ b) + (a - b);
                }
                expected = ((expected << 2) ^ (b * 5)) + a;
                ((int)staticMethod.Invoke(null, [a, b])!).ShouldBe(expected);
            }

            var instance = Activator.CreateInstance(svcType, [17])!;
            var instanceMethod = svcType.GetMethod("InstanceCompute")!;
            int expectedInst = 20 ^ (17 * 3);
            for (int i = 0; i < 6; i++)
                expectedInst += (i * 3) ^ 3;
            ((int)instanceMethod.Invoke(instance, [3, 6])!).ShouldBe(expectedInst);

            var textMethod = svcType.GetMethod("AccumulateTextAndNumbers")!;
            ((string)textMethod.Invoke(null, [4, "sum"])!).ShouldBe("sum:1234=20");
            return 0;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task OutlineMethods_ExecutesIdenticallyAcrossAllRuntimeProfiles(RuntimeProfile profile)
    {
        const string source = """
            public enum OpKind { Add = 1, Mix = 2 }

            public struct PairAcc
            {
                public int Sum;
                public int Xor;
            }

            public static class ProfileSample
            {
                private static int Step(int v, OpKind kind) =>
                    kind == OpKind.Add ? (v + 13) : (v ^ 0x5A5A);

                public static int Evaluate(int n, int seed, OpKind kind)
                {
                    var acc = new PairAcc { Sum = seed, Xor = seed ^ 0x1357 };
                    for (int i = 1; i <= n; i++)
                    {
                        int d = Step(i + seed, kind);
                        acc.Sum += d;
                        acc.Xor ^= d;
                    }
                    return acc.Sum ^ acc.Xor;
                }

                public static double MixDoubles(int count, double scale)
                {
                    double total = 1.5;
                    for (int i = 1; i <= count; i++)
                    {
                        total += (i * scale) / (i + 1);
                    }
                    return total;
                }
            }
            """;

        var inputPath = CompileAssembly(source, $"OutlineProf_{profile}", OptimizationLevel.Release);
        var outputPath = Path.Combine(_dir, $"OutlineProf_{profile}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 100;
        settings.ControlFlow.OutlineMethods = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBeGreaterThanOrEqualTo(2);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var sample = obfModule.Types.Single(t => t.Name == "ProfileSample");
            sample.Methods.Count(m => m.IsPrivate && m.IsStatic && m.IsNoInlining).ShouldBeGreaterThanOrEqualTo(2);
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var sample = asm.GetType("ProfileSample")!;
            var opKindType = asm.GetType("OpKind")!;
            var eval = sample.GetMethod("Evaluate")!;
            var mix = sample.GetMethod("MixDoubles")!;

            var addEnum = Enum.ToObject(opKindType, 1);
            var mixEnum = Enum.ToObject(opKindType, 2);

            ((int)eval.Invoke(null, [5, 11, addEnum])!).ShouldBe(ExpectedEval(5, 11, 1));
            ((int)eval.Invoke(null, [7, -4, mixEnum])!).ShouldBe(ExpectedEval(7, -4, 2));

            double expectedDouble = 1.5;
            for (int i = 1; i <= 5; i++)
                expectedDouble += (i * 2.25) / (i + 1);
            ((double)mix.Invoke(null, [5, 2.25])!).ShouldBe(expectedDouble, 1e-12);
            return 0;
        });

        static int ExpectedEval(int n, int seed, int kind)
        {
            int sum = seed;
            int xor = seed ^ 0x1357;
            for (int i = 1; i <= n; i++)
            {
                int v = i + seed;
                int d = kind == 1 ? (v + 13) : (v ^ 0x5A5A);
                sum += d;
                xor ^= d;
            }
            return sum ^ xor;
        }
    }

    [Fact]
    public async Task OutlineMethods_CombinedWithControlFlowCombinedAndSymbolRenaming_RenamesHelpersAndExecutesCleanly()
    {
        const string source = """
            public class CombinedTarget
            {
                private readonly int _salt = 29;

                private int Scramble(int v) => (v * 31) ^ _salt;

                public int RunPipeline(int a, int b)
                {
                    int x = Scramble(a + 5);
                    int y = Scramble(b + 9);
                    for (int i = 0; i < 4; i++)
                    {
                        x = (x + y + i) ^ _salt;
                        y = (y - a) + i;
                    }
                    return x ^ y;
                }

                public static string FormatCheck(int n)
                {
                    int acc = 0;
                    for (int i = 1; i <= n; i++)
                        acc += i * i;
                    return "SumSquares:" + acc;
                }
            }
            """;

        var inputPath = CompileAssembly(source, "OutlineCombined", OptimizationLevel.Release);
        var outputPath = Path.Combine(_dir, "OutlineCombined.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Combined;
        settings.ControlFlow.Intensity = 100;
        settings.ControlFlow.OutlineMethods = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.InlineStrings = true;
        settings.ConstantEncryption.Enabled = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var targetType = obfModule.Types.Single(t => t.Name == "CombinedTarget");
            targetType.Methods.ShouldNotContain(m => m.Name.String.StartsWith("<ObfyOutline>", StringComparison.Ordinal));
            targetType.Methods.ShouldContain(m => m.IsPrivate && m.IsStatic && m.IsNoInlining);
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var targetType = asm.GetType("CombinedTarget")!;
            var instance = Activator.CreateInstance(targetType)!;
            var run = targetType.GetMethod("RunPipeline")!;
            var fmt = targetType.GetMethod("FormatCheck")!;

            int x = ((10 + 5) * 31) ^ 29;
            int y = ((7 + 9) * 31) ^ 29;
            for (int i = 0; i < 4; i++)
            {
                x = (x + y + i) ^ 29;
                y = (y - 10) + i;
            }
            ((int)run.Invoke(instance, [10, 7])!).ShouldBe(x ^ y);
            ((string)fmt.Invoke(null, [5])!).ShouldBe("SumSquares:55");
            return 0;
        });
    }

    [Fact]
    public async Task OutlineMethods_SkipsIneligibleMethodsAndConstructs_AndExecutesAllSafely()
    {
        const string source = """
            using System;
            using System.Reflection;

            public struct CounterStruct
            {
                public int Value;
                public int Increment(int delta)
                {
                    Value += delta;
                    Value *= 2;
                    Value ^= 7;
                    return Value;
                }
            }

            public static class EdgeCases
            {
                public static T EchoGeneric<T>(T value)
                {
                    T copy = value;
                    return copy;
                }

                public static int WithTryCatch(int x)
                {
                    try
                    {
                        int a = x + 3;
                        int b = a * 2;
                        return b - 1;
                    }
                    catch
                    {
                        return -1;
                    }
                }

                public static int WithByRefParam(ref int target, int delta)
                {
                    target += delta;
                    target *= 3;
                    return target;
                }

                public static int WithSpanLocal(int a, int b)
                {
                    Span<int> buf = stackalloc int[2];
                    buf[0] = a;
                    buf[1] = b;
                    return buf[0] + buf[1];
                }

                [Obfuscation(Feature = "controlflow", Exclude = true)]
                public static int ExcludedMethod(int a, int b)
                {
                    int r = a * 3;
                    r += b * 5;
                    r ^= 13;
                    return r;
                }
            }
            """;

        var inputPath = CompileAssembly(source, "OutlineEdges");
        var outputPath = Path.Combine(_dir, "OutlineEdges.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 0;
        settings.ControlFlow.OutlineMethods = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var structType = obfModule.Types.Single(t => t.Name == "CounterStruct");
            structType.Methods.ShouldNotContain(m => m.IsNoInlining);

            var edgeType = obfModule.Types.Single(t => t.Name == "EdgeCases");
            edgeType.Methods.ShouldNotContain(m => m.IsNoInlining);
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var structType = asm.GetType("CounterStruct")!;
            object boxed = Activator.CreateInstance(structType)!;
            ((int)structType.GetMethod("Increment")!.Invoke(boxed, [5])!).ShouldBe(((0 + 5) * 2) ^ 7);

            var edgeType = asm.GetType("EdgeCases")!;
            var gen = edgeType.GetMethod("EchoGeneric")!.MakeGenericMethod(typeof(int));
            ((int)gen.Invoke(null, [42])!).ShouldBe(42);
            ((int)edgeType.GetMethod("WithTryCatch")!.Invoke(null, [10])!).ShouldBe(25);

            var byRefArgs = new object[] { 4, 3 };
            ((int)edgeType.GetMethod("WithByRefParam")!.Invoke(null, byRefArgs)!).ShouldBe(21);
            ((int)byRefArgs[0]).ShouldBe(21);

            ((int)edgeType.GetMethod("WithSpanLocal")!.Invoke(null, [8, 9])!).ShouldBe(17);
            ((int)edgeType.GetMethod("ExcludedMethod")!.Invoke(null, [2, 4])!).ShouldBe((6 + 20) ^ 13);
            return 0;
        });
    }

    [Fact]
    public async Task OutlineMethods_SkipsBaseVirtualCallsAndStackTraceConstructors_WhileOutliningRegularMethods()
    {
        const string source = """
            using System;
            using System.Diagnostics;
            using System.Runtime.CompilerServices;
            using System.Text;
            using System.Text.Json;

            public class VirtualBase
            {
                public virtual int Transform(int x)
                {
                    int v = (x * 3) + 5;
                    return v ^ 0x11;
                }

                public override string ToString() => "BaseNode";
            }

            public class DerivedWorker : VirtualBase
            {
                public override int Transform(int x)
                {
                    int baseVal = base.Transform(x + 2);
                    return (baseVal * 7) + 1;
                }

                public override string ToString()
                {
                    string parent = base.ToString()!;
                    int len = parent.Length;
                    return parent + ":" + len;
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public string ReadStackTraceTopMethod()
                {
                    var trace = new StackTrace(false);
                    var frame = trace.GetFrame(0);
                    return frame?.GetMethod()?.Name ?? string.Empty;
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public string ReadStackFrameTopMethod()
                {
                    var frame = new StackFrame(0, false);
                    return frame.GetMethod()?.Name ?? string.Empty;
                }

                public static int RegularCompute(int a, int b)
                {
                    int acc = (a * 11) + 7;
                    if ((acc & 1) == 0)
                    {
                        acc = (acc ^ b) + (a - b);
                    }
                    acc = (acc << 2) ^ (b * 3);
                    return acc + a;
                }

                public static int ParseJsonSum(string json)
                {
                    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
                    int sum = 0;
                    while (reader.Read())
                    {
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int val))
                            sum += val;
                    }
                    return sum;
                }

                public static string FormatInterpolated(int a, int b)
                {
                    return $"sum:{a + b}:prod:{a * b}";
                }
            }
            """;

        var inputPath = CompileAssembly(source, "OutlineGuards", OptimizationLevel.Release);
        var outputPath = Path.Combine(_dir, "OutlineGuards.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 0;
        settings.ControlFlow.OutlineMethods = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var derived = obfModule.Types.Single(t => t.Name == "DerivedWorker");
            var helpers = derived.Methods
                .Where(m => m.Name.String.StartsWith("<ObfyOutline>", StringComparison.Ordinal))
                .ToList();

            static bool CallsOutlinedHelper(MethodDef method) =>
                method.HasBody && method.Body.Instructions.Any(i =>
                    i.OpCode == OpCodes.Call &&
                    i.Operand is MethodDef md &&
                    md.Name.String.StartsWith("<ObfyOutline>", StringComparison.Ordinal));

            // Regular eligible code MUST be outlined.
            CallsOutlinedHelper(derived.FindMethod("RegularCompute")!).ShouldBeTrue();

            // base.VirtualMethod(), base.ToString(), new StackTrace(), new StackFrame(), and interpolated handler MUST NOT be outlined.
            CallsOutlinedHelper(derived.FindMethod("Transform")!).ShouldBeFalse();
            CallsOutlinedHelper(derived.FindMethod("ToString")!).ShouldBeFalse();
            CallsOutlinedHelper(derived.FindMethod("ReadStackTraceTopMethod")!).ShouldBeFalse();
            CallsOutlinedHelper(derived.FindMethod("ReadStackFrameTopMethod")!).ShouldBeFalse();
            CallsOutlinedHelper(derived.FindMethod("FormatInterpolated")!).ShouldBeFalse();

            // No outlined helper may take a ref-struct parameter/local or contain base.VirtualMethod / StackTrace / StackFrame calls.
            foreach (var helper in helpers)
            {
                helper.MethodSig.Params.ShouldNotContain(p =>
                    p.FullName.Contains("Utf8JsonReader", StringComparison.Ordinal) ||
                    p.FullName.Contains("DefaultInterpolatedStringHandler", StringComparison.Ordinal));
                helper.Body.Variables.ShouldNotContain(v =>
                    v.Type.FullName.Contains("Utf8JsonReader", StringComparison.Ordinal) ||
                    v.Type.FullName.Contains("DefaultInterpolatedStringHandler", StringComparison.Ordinal));
                helper.Body.Instructions.Any(i =>
                    i.Operand is IMethod m &&
                    m.DeclaringType != null &&
                    (m.DeclaringType.FullName == "System.Diagnostics.StackTrace" ||
                     m.DeclaringType.FullName == "System.Diagnostics.StackFrame" ||
                     m.DeclaringType.FullName == "VirtualBase")).ShouldBeFalse();
            }
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var derivedType = asm.GetType("DerivedWorker")!;
            var instance = Activator.CreateInstance(derivedType)!;

            int expectedTransform = ((((4 + 2) * 3 + 5) ^ 0x11) * 7) + 1;
            ((int)derivedType.GetMethod("Transform")!.Invoke(instance, [4])!).ShouldBe(expectedTransform);
            ((string)derivedType.GetMethod("ToString")!.Invoke(instance, null)!).ShouldBe("BaseNode:8");
            ((string)derivedType.GetMethod("ReadStackTraceTopMethod")!.Invoke(instance, null)!).ShouldBe("ReadStackTraceTopMethod");
            ((string)derivedType.GetMethod("ReadStackFrameTopMethod")!.Invoke(instance, null)!).ShouldBe("ReadStackFrameTopMethod");
            int expectedRegular = (5 * 11) + 7;
            if ((expectedRegular & 1) == 0)
                expectedRegular = (expectedRegular ^ 9) + (5 - 9);
            expectedRegular = ((expectedRegular << 2) ^ (9 * 3)) + 5;
            ((int)derivedType.GetMethod("RegularCompute")!.Invoke(null, [5, 9])!).ShouldBe(expectedRegular);
            ((int)derivedType.GetMethod("ParseJsonSum")!.Invoke(null, ["[10, 20, 12]"])!).ShouldBe(42);
            ((string)derivedType.GetMethod("FormatInterpolated")!.Invoke(null, [3, 4])!).ShouldBe("sum:7:prod:12");
            return 0;
        });
    }

    [Fact]
    public async Task OutlineMethods_RejectsUnresolvedSpanHandlerReaderWriterParamsAsPotentialRefStructs()
    {
        // Compile a separate external assembly whose types end in Span / Handler / Reader / Writer,
        // then load the consumer with an isolated (unresolving) ModuleContext so TypeRef.ResolveTypeDef() == null.
        const string extSource = """
            namespace ExternalLib
            {
                public ref struct CustomTokenSpan { public int Length; }
                public ref struct CustomStringHandler { public int Count; }
                public ref struct CustomPacketReader { public int Pos; }
                public ref struct CustomPacketWriter { public int Pos; }
            }
            """;

        var extRefs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();

        var extComp = CSharpCompilation.Create(
            "ExternalRefLib",
            [CSharpSyntaxTree.ParseText(extSource)],
            extRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        var extPath = Path.Combine(_dir, "ExternalRefLib.dll");
        using (var fs = File.Create(extPath))
            extComp.Emit(fs).Success.ShouldBeTrue();

        const string consumerSource = """
            using ExternalLib;

            public static class UnresolvedRefConsumer
            {
                public static int UseSpan(CustomTokenSpan s) { int a = s.Length; int b = a + 1; return b * 2; }
                public static int UseHandler(CustomStringHandler h) { int a = h.Count; int b = a + 2; return b * 3; }
                public static int UseReader(CustomPacketReader r) { int a = r.Pos; int b = a + 3; return b * 4; }
                public static int UseWriter(CustomPacketWriter w) { int a = w.Pos; int b = a + 4; return b * 5; }
            }
            """;

        var consumerComp = CSharpCompilation.Create(
            "UnresolvedConsumer",
            [CSharpSyntaxTree.ParseText(consumerSource)],
            [.. extRefs, MetadataReference.CreateFromFile(extPath)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        var consumerBytes = new MemoryStream();
        consumerComp.Emit(consumerBytes).Success.ShouldBeTrue();

        // Load with a fresh ModuleContext that has NO search paths to ExternalRefLib so TypeRef cannot resolve.
        var isolatedContext = new ModuleContext();
        using var module = ModuleDefMD.Load(consumerBytes.ToArray(), isolatedContext);

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 0;
        settings.ControlFlow.OutlineMethods = true;

        var pipelineCtx = PipelineContext.ForAssembly(module, settings);
        var result = await new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance)
            .ObfuscateAsync(pipelineCtx);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var consumerType = module.Types.Single(t => t.Name == "UnresolvedRefConsumer");
        var helpers = consumerType.Methods
            .Where(m => m.Name.String.StartsWith("<ObfyOutline>", StringComparison.Ordinal))
            .ToList();
        foreach (var helper in helpers)
        {
            helper.MethodSig.Params.ShouldNotContain(p =>
                p.FullName.Contains("CustomTokenSpan", StringComparison.Ordinal) ||
                p.FullName.Contains("CustomStringHandler", StringComparison.Ordinal) ||
                p.FullName.Contains("CustomPacketReader", StringComparison.Ordinal) ||
                p.FullName.Contains("CustomPacketWriter", StringComparison.Ordinal));
        }
    }

    private static List<int> ExtractXorMaskConstants(IList<Instruction> instructions)
    {
        var keys = new List<int>();
        for (var i = 1; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode == OpCodes.Xor && instructions[i - 1].IsLdcI4())
                keys.Add(instructions[i - 1].GetLdcI4Value());
        }
        return keys;
    }

    private static List<int> ExtractDecodedParamXorKeys(MethodDef helper)
    {
        var keys = new List<int>();
        var ins = helper.Body.Instructions;
        for (var i = 0; i <= ins.Count - 4; i++)
        {
            if (ins[i].IsLdarg() &&
                ins[i + 1].IsLdcI4() &&
                ins[i + 2].OpCode == OpCodes.Xor &&
                ins[i + 3].IsStarg())
            {
                keys.Add(ins[i + 1].GetLdcI4Value());
            }
        }
        return keys;
    }

    #endregion

    #region OBF-043: Steganographic / Tamper-Evident Watermarking

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task SteganographicWatermark_HidesIdFromPeAndHeaps_SurvivesRenaming_AndRoundTripsAcrossProfiles(
        RuntimeProfile profile)
    {
        const string watermarkId = "acme-corp-customer-2026-build-918273645-Ω🚀";
        const string source = """
            public static class ProductInfo
            {
                public static int ComputeLicenseTag(int seed) => (seed * 37) ^ 0x4242;
            }
            """;

        var inputPath = CompileAssembly(source, $"StegWm_{profile}");
        var outputPath = Path.Combine(_dir, $"StegWm_{profile}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.Watermark.Enabled = true;
        settings.Watermark.Id = watermarkId;
        settings.Watermark.Steganographic = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Metadata.RemoveDebugInfo = true;
        settings.Metadata.RemoveAttributes = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThanOrEqualTo(1);

        var peBytes = await File.ReadAllBytesAsync(outputPath);

        // Zero plaintext watermark ID in #US, #Strings, #Blob, or anywhere in raw PE bytes (UTF-8 or UTF-16LE).
        peBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(watermarkId)).ShouldBe(-1);
        peBytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(watermarkId)).ShouldBe(-1);

        // Zero conspicuous WatermarkAttribute or Obfy.Runtime fingerprints anywhere in raw PE bytes.
        peBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("WatermarkAttribute")).ShouldBe(-1);
        peBytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("WatermarkAttribute")).ShouldBe(-1);
        peBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("Obfy.Runtime")).ShouldBe(-1);

        using (var obfModule = ModuleDefMD.Load(peBytes))
        {
            obfModule.GetTypes().ShouldNotContain(t => t.Name.String.Contains("Watermark", StringComparison.OrdinalIgnoreCase));
            obfModule.Assembly.CustomAttributes.ShouldNotContain(a => a.TypeFullName.Contains("Watermark", StringComparison.OrdinalIgnoreCase));
            obfModule.GetTypes().Any(t => string.Equals(t.Namespace?.String, "Obfy.Runtime", StringComparison.Ordinal)).ShouldBeFalse();

            WatermarkObfuscator.TryReadSteganographicWatermark(obfModule, out var moduleRecovered).ShouldBeTrue();
            moduleRecovered.ShouldBe(watermarkId);
        }

        WatermarkObfuscator.TryReadSteganographicWatermark(outputPath, out var pathRecovered).ShouldBeTrue();
        pathRecovered.ShouldBe(watermarkId);

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("ProductInfo")!;
            ((int)t.GetMethod("ComputeLicenseTag")!.Invoke(null, [12])!).ShouldBe((12 * 37) ^ 0x4242);
            return 0;
        });
    }

    [Fact]
    public async Task SteganographicWatermark_RejectsTamperedBlobBytes_AcrossMagicSaltLengthCiphertextAndHmac()
    {
        // > 32 UTF-8 bytes exercises multi-block keystream encryption and HMAC verification.
        const string watermarkId = "tenant-eu-west-01-enterprise-license-2026-000042-long-payload";
        const string source = """
            public static class TamperCheckSample
            {
                public static int Ping() => 200;
            }
            """;

        var inputPath = CompileAssembly(source, "StegTamper");
        var outputPath = Path.Combine(_dir, "StegTamper.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Watermark.Enabled = true;
        settings.Watermark.Id = watermarkId;
        settings.Watermark.Steganographic = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var cleanPe = await File.ReadAllBytesAsync(outputPath);
        WatermarkObfuscator.TryReadSteganographicWatermark(outputPath, out var cleanId).ShouldBeTrue();
        cleanId.ShouldBe(watermarkId);

        int blobFileOffset;
        int blobLength;
        using (var obfModule = ModuleDefMD.Load(cleanPe))
        {
            var rvaField = obfModule.GetTypes()
                .SelectMany(t => t.Fields)
                .Single(f => f.IsStatic && f.HasFieldRVA && f.InitialValue is { Length: > 0 } init &&
                             WatermarkObfuscator.TryDecodeSteganographicPayload(init, out _));

            blobLength = rvaField.InitialValue!.Length;
            blobFileOffset = (int)obfModule.Metadata.PEImage.ToFileOffset(rvaField.RVA);
            cleanPe.AsSpan(blobFileOffset, blobLength).SequenceEqual(rvaField.InitialValue).ShouldBeTrue();
        }

        // Flip 1 bit in each region: masked magic (0), salt (5), masked length (12), ciphertext (16), and HMAC (end - 1).
        var tamperOffsets = new[] { 0, 5, 12, 16, blobLength - 1 };
        foreach (var relativeOffset in tamperOffsets)
        {
            var tamperedPe = (byte[])cleanPe.Clone();
            tamperedPe[blobFileOffset + relativeOffset] ^= 0x01;

            var tamperedPath = Path.Combine(_dir, $"StegTamper_{relativeOffset}.dll");
            await File.WriteAllBytesAsync(tamperedPath, tamperedPe);

            WatermarkObfuscator.TryReadSteganographicWatermark(tamperedPath, out var tamperedId).ShouldBeFalse(
                $"Expected HMAC/payload verification to fail when flipping byte at blob offset {relativeOffset}.");
            tamperedId.ShouldBeNull();
        }
    }

    [Fact]
    public async Task SteganographicWatermark_IdempotentAndReplaceable_AndPlaintextRemainsUntouchedWhenFlagIsFalse()
    {
        var inputPath = CompileAssembly("public static class WmHost { public static int Ok() => 1; }", "WmReplace");

        var bytes = await File.ReadAllBytesAsync(inputPath);
        using var stegModule = ModuleDefMD.Load(bytes);
        var wm = new WatermarkObfuscator(NullLogger<WatermarkObfuscator>.Instance);

        var stegCtx = PipelineContext.ForAssembly(stegModule, new ObfySettings
        {
            Watermark = { Enabled = true, Id = "first-id", Steganographic = true }
        });
        (await wm.ObfuscateAsync(stegCtx)).Success.ShouldBeTrue();
        WatermarkObfuscator.TryReadSteganographicWatermark(stegModule, out var id1).ShouldBeTrue();
        id1.ShouldBe("first-id");

        // Same ID: no-op with warning.
        stegCtx.Warnings.Clear();
        var sameRes = await wm.ObfuscateAsync(stegCtx);
        sameRes.Success.ShouldBeTrue();
        sameRes.Statistics.ProtectionsApplied.ShouldBe(0);
        stegCtx.Warnings.ShouldContain(w => w.Contains("already present", StringComparison.OrdinalIgnoreCase));

        // Different ID: replaces blob cleanly.
        stegCtx.Settings.Watermark.Id = "second-replaced-id";
        stegCtx.Warnings.Clear();
        var replaceRes = await wm.ObfuscateAsync(stegCtx);
        replaceRes.Success.ShouldBeTrue();
        replaceRes.Statistics.ProtectionsApplied.ShouldBe(1);
        WatermarkObfuscator.TryReadSteganographicWatermark(stegModule, out var id2).ShouldBeTrue();
        id2.ShouldBe("second-replaced-id");

        // Legacy plaintext mode when Steganographic == false remains unchanged and does not match steg reader.
        using var plainModule = ModuleDefMD.Load(bytes);
        var plainCtx = PipelineContext.ForAssembly(plainModule, new ObfySettings
        {
            Watermark = { Enabled = true, Id = "legacy-plain", Steganographic = false }
        });
        (await wm.ObfuscateAsync(plainCtx)).Success.ShouldBeTrue();
        plainModule.Assembly.CustomAttributes.ShouldContain(a => a.AttributeType.Name == WatermarkObfuscator.AttributeTypeName);
        WatermarkObfuscator.TryReadSteganographicWatermark(plainModule, out var plainRead).ShouldBeFalse();
        plainRead.ShouldBeNull();
    }

    [Fact]
    public async Task SteganographicWatermark_AllowsReobfuscationViaObfuscationServiceWithoutRenaming_AndEmitsZeroObfyRuntimeString()
    {
        const string source = """
            public static class ReobfTarget
            {
                public static int Add(int a, int b) => a + b;
            }
            """;

        var inputPath = CompileAssembly(source, "StegReobfNoRename");
        var pass1Path = Path.Combine(_dir, "StegReobf.pass1.dll");
        var pass2SamePath = Path.Combine(_dir, "StegReobf.pass2same.dll");
        var pass3ReplacePath = Path.Combine(_dir, "StegReobf.pass3replace.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = false;
        settings.Watermark.Enabled = true;
        settings.Watermark.Steganographic = true;
        settings.Watermark.Id = "build-001";

        // Pass 1: embed steganographic watermark without SymbolRenaming.
        var res1 = await service.ObfuscateAsync(inputPath, pass1Path, settings);
        res1.Success.ShouldBeTrue(res1.ErrorMessage);
        await AssertNoObfyRuntimeAndReadId(pass1Path, "build-001");

        // Pass 2: re-obfuscate via ObfuscationService (ProtectedInputGuard) with same ID and SymbolRenaming.Enabled = false.
        var res2 = await service.ObfuscateAsync(pass1Path, pass2SamePath, settings);
        res2.Success.ShouldBeTrue(res2.ErrorMessage);
        res2.Warnings.ShouldContain(w => w.Contains("already present", StringComparison.OrdinalIgnoreCase));
        await AssertNoObfyRuntimeAndReadId(pass2SamePath, "build-001");

        // Pass 3: re-obfuscate via ObfuscationService with new ID and SymbolRenaming.Enabled = false.
        settings.Watermark.Id = "build-002-replaced";
        var res3 = await service.ObfuscateAsync(pass2SamePath, pass3ReplacePath, settings);
        res3.Success.ShouldBeTrue(res3.ErrorMessage);
        res3.Warnings.ShouldContain(w => w.Contains("Replaced", StringComparison.OrdinalIgnoreCase));
        await AssertNoObfyRuntimeAndReadId(pass3ReplacePath, "build-002-replaced");

        WithLoadedAssembly(pass3ReplacePath, asm =>
        {
            var t = asm.GetType("ReobfTarget")!;
            ((int)t.GetMethod("Add")!.Invoke(null, [17, 25])!).ShouldBe(42);
            return 0;
        });

        static async Task AssertNoObfyRuntimeAndReadId(string dllPath, string expectedId)
        {
            var bytes = await File.ReadAllBytesAsync(dllPath);
            bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("Obfy.Runtime")).ShouldBe(-1);
            bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("Obfy.Runtime")).ShouldBe(-1);

            using var mod = ModuleDefMD.Load(bytes);
            mod.GetTypes().Any(t => string.Equals(t.Namespace?.String, "Obfy.Runtime", StringComparison.Ordinal)).ShouldBeFalse();
            mod.Metadata.StringsStream.StreamHeader.ShouldNotBeNull();
            WatermarkObfuscator.TryReadSteganographicWatermark(mod, out var recovered).ShouldBeTrue();
            recovered.ShouldBe(expectedId);
        }
    }

    #endregion
}
