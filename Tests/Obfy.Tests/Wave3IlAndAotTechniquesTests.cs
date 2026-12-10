using System.Reflection;
using System.Resources;
using System.Runtime.Loader;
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
using Obfy.Core.Services.Reporting;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public class Wave3IlAndAotTechniquesTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave3a");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region Helpers

    private string CompileAssembly(
        string source,
        string assemblyName,
        OutputKind kind = OutputKind.DynamicallyLinkedLibrary,
        string[]? referencePaths = null,
        params ResourceDescription[] resources)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        if (referencePaths is { Length: > 0 })
            refs = refs.Concat(referencePaths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));

        var ext = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
        var path = Path.Combine(_dir, assemblyName + ext);
        using var fs = File.Create(path);
        var emit = compilation.Emit(fs, manifestResources: resources);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static byte[] BuildResources(params (string Key, object Value)[] entries)
    {
        using var ms = new MemoryStream();
        using (var writer = new ResourceWriter(ms))
        {
            foreach (var (key, value) in entries)
                writer.AddResource(key, value);
            writer.Generate();
        }

        return ms.ToArray();
    }

    private static T WithLoadedAssembly<T>(string path, Func<Assembly, T> body, params string[] preloadPaths)
    {
        var alc = new AssemblyLoadContext($"wave3a-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            foreach (var preload in preloadPaths)
                alc.LoadFromAssemblyPath(preload);
            return body(alc.LoadFromAssemblyPath(path));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static ModuleDefUser CreateEmptyModule(string name)
    {
        var module = new ModuleDefUser(name, Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var assembly = new AssemblyDefUser(name, new Version(1, 0, 0, 0));
        assembly.Modules.Add(module);
        return module;
    }

    #endregion

    #region Settings & Clone Contracts

    [Fact]
    public void Settings_NewWave3Flags_DefaultToFalse_CloneCleanly_AndResetOnPreset()
    {
        var defaults = new ObfySettings();
        defaults.ConstantEncryption.EnableMbaExpressions.ShouldBeFalse();
        defaults.StringEncryption.InlineStrings.ShouldBeFalse();
        defaults.SymbolRenaming.OverloadInduction.ShouldBeFalse();
        defaults.Metadata.StripAssemblyMetadata.ShouldBeFalse();

        var custom = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ConstantEncryption = { Enabled = true, EnableMbaExpressions = true },
            StringEncryption = { Enabled = true, InlineStrings = true },
            SymbolRenaming = { Enabled = true, OverloadInduction = true },
            Metadata = { StripAssemblyMetadata = true }
        };

        var clone = custom.Clone();
        clone.ConstantEncryption.EnableMbaExpressions.ShouldBeTrue();
        clone.StringEncryption.InlineStrings.ShouldBeTrue();
        clone.SymbolRenaming.OverloadInduction.ShouldBeTrue();
        clone.Metadata.StripAssemblyMetadata.ShouldBeTrue();

        // Custom ApplyLevel preserves flags; preset ApplyLevel resets opt-in flags to false.
        clone.ApplyLevel();
        clone.ConstantEncryption.EnableMbaExpressions.ShouldBeTrue();
        clone.StringEncryption.InlineStrings.ShouldBeTrue();
        clone.SymbolRenaming.OverloadInduction.ShouldBeTrue();
        clone.Metadata.StripAssemblyMetadata.ShouldBeTrue();

        clone.Level = ObfuscationLevel.Standard;
        clone.ApplyLevel();
        clone.ConstantEncryption.EnableMbaExpressions.ShouldBeFalse();
        clone.StringEncryption.InlineStrings.ShouldBeFalse();
        clone.SymbolRenaming.OverloadInduction.ShouldBeFalse();
        clone.Metadata.StripAssemblyMetadata.ShouldBeFalse();

        // Original remains untouched.
        custom.ConstantEncryption.EnableMbaExpressions.ShouldBeTrue();
        custom.StringEncryption.InlineStrings.ShouldBeTrue();
        custom.SymbolRenaming.OverloadInduction.ShouldBeTrue();
        custom.Metadata.StripAssemblyMetadata.ShouldBeTrue();
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("aggressive")]
    public void ObfyConfigLoader_PresetWithWave3OptInFlags_PreservesFlagsAndMarksDiffersFromPreset(string level)
    {
        var cases = new (string JsonFragment, Func<ObfySettings, bool> ReadFlag)[]
        {
            (""" "stringEncryption": { "inlineStrings": true } """, s => s.StringEncryption.InlineStrings),
            (""" "constantEncryption": { "enableMbaExpressions": true } """, s => s.ConstantEncryption.EnableMbaExpressions),
            (""" "symbolRenaming": { "overloadInduction": true } """, s => s.SymbolRenaming.OverloadInduction),
            (""" "metadata": { "stripAssemblyMetadata": true } """, s => s.Metadata.StripAssemblyMetadata)
        };

        foreach (var (fragment, readFlag) in cases)
        {
            var json = $$"""{ "level": "{{level}}", {{fragment}} }""";
            var loaded = ObfyConfigLoader.LoadFromJson(json);

            readFlag(loaded.Settings).ShouldBeTrue($"Expected {fragment} to survive load under level '{level}'.");
            ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue(
                $"Expected DiffersFromPreset to be true for {fragment} under level '{level}'.");

            // Mirror CLI loader promotion to Custom so SettingsPreparer does not reset the opt-in flag.
            loaded.Settings.Level = ObfuscationLevel.Custom;
            SettingsPreparer.TryPrepare(loaded.Settings, NullLogger.Instance, out var prepared, out _, out var failure)
                .ShouldBeTrue(failure?.ErrorMessage);
            readFlag(prepared!).ShouldBeTrue();
        }

        var combinedJson = $$"""
            {
              "level": "{{level}}",
              "stringEncryption": { "inlineStrings": true },
              "constantEncryption": { "enableMbaExpressions": true },
              "symbolRenaming": { "overloadInduction": true },
              "metadata": { "stripAssemblyMetadata": true }
            }
            """;
        var combined = ObfyConfigLoader.LoadFromJson(combinedJson);
        combined.Settings.StringEncryption.InlineStrings.ShouldBeTrue();
        combined.Settings.ConstantEncryption.EnableMbaExpressions.ShouldBeTrue();
        combined.Settings.SymbolRenaming.OverloadInduction.ShouldBeTrue();
        combined.Settings.Metadata.StripAssemblyMetadata.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(combined.Settings).ShouldBeTrue();
    }

    [Fact]
    public void ReportService_BuildReport_SetsMetadataRemovalEnabled_WhenOnlyStripAssemblyMetadataIsTrue()
    {
        var html = new HtmlReportGenerator(NullLogger<HtmlReportGenerator>.Instance);
        var json = new JsonReportGenerator(NullLogger<JsonReportGenerator>.Instance);
        var reportService = new ReportService(NullLogger<ReportService>.Instance, html, json);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Metadata.RemoveDebugInfo = false;
        settings.Metadata.RemoveAttributes = false;
        settings.Metadata.StripDocumentation = false;
        settings.Metadata.StripAssemblyMetadata = true;

        var result = ObfuscationResult.Successful(new ObfuscationStatistics { MetadataItemsRemoved = 3 });
        var report = reportService.BuildReport(result, settings);

        report.SettingsUsed.MetadataRemovalEnabled.ShouldBeTrue();
    }

    #endregion

    #region OBF-032: MBA Expression Obfuscation

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task MbaExpressions_RewritesInt32BinaryOps_PreservesNonInt32AndChecked_AndExecutesIdentically(
        RuntimeProfile profile)
    {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;

            public static class MbaMath
            {
                public static int Add32(int x, int y) => x + y;
                public static int Sub32(int x, int y) => x - y;
                public static int Xor32(int x, int y) => x ^ y;
                public static int Or32(int x, int y) => x | y;
                public static int And32(int x, int y) => x & y;

                public static int CombinedWithConstants(int x, int y)
                {
                    int a = (x + 1337) ^ (y - 42);
                    int b = (a | 0x10F0) & (x + y);
                    return b + 0x123456;
                }

                public static int BranchedAdd(int x, int y, bool flag)
                {
                    int z = flag ? x : y;
                    return z + (flag ? 100 : 200);
                }

                public static long Add64(long x, long y) => x + y;
                public static long Sub64(long x, long y) => x - y;
                public static double AddDouble(double x, double y) => x + y;
                public static float SubFloat(float x, float y) => x - y;
                public static nint AddNative(nint x, nint y) => x + y;
                public static int CheckedAdd(int x, int y) => checked(x + y);
                public static int CheckedSub(int x, int y) => checked(x - y);

                public static int ByRefOffset(int[] arr, int delta)
                {
                    ref int first = ref arr[0];
                    ref int second = ref Unsafe.Add(ref first, delta);
                    return second;
                }
            }
            """;

        var inputPath = CompileAssembly(source, $"MbaLib_{profile}");
        var outputPath = Path.Combine(_dir, $"MbaLib_{profile}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.EncryptIntegers = true;
        settings.ConstantEncryption.EncryptLongs = false;
        settings.ConstantEncryption.EncryptFloats = false;
        settings.ConstantEncryption.EncryptDoubles = false;
        settings.ConstantEncryption.EnableMbaExpressions = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(0);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var mathType = obfModule.Types.Single(t => t.Name == "MbaMath");

            // Pure single-op Int32 methods must no longer start with simple 1-instruction binary ops:
            // Add/Sub/Xor/Or/And are expanded using temp locals and Shift/Bitwise ops.
            var add32 = mathType.FindMethod("Add32")!;
            add32.Body.InitLocals.ShouldBeTrue();
            add32.Body.Variables.Count.ShouldBeGreaterThanOrEqualTo(2);
            add32.Body.Instructions.Any(i => i.OpCode.Code == Code.Xor).ShouldBeTrue();
            add32.Body.Instructions.Any(i => i.OpCode.Code == Code.And).ShouldBeTrue();
            add32.Body.Instructions.Any(i => i.OpCode.Code == Code.Shl).ShouldBeTrue();

            var sub32 = mathType.FindMethod("Sub32")!;
            sub32.Body.Instructions.Any(i => i.OpCode.Code == Code.Not).ShouldBeTrue();
            sub32.Body.Instructions.Any(i => i.OpCode.Code == Code.Shl).ShouldBeTrue();

            var xor32 = mathType.FindMethod("Xor32")!;
            xor32.Body.Instructions.Any(i => i.OpCode.Code == Code.Xor).ShouldBeFalse();
            xor32.Body.Instructions.Any(i => i.OpCode.Code == Code.Or).ShouldBeTrue();
            xor32.Body.Instructions.Any(i => i.OpCode.Code == Code.And).ShouldBeTrue();

            var or32 = mathType.FindMethod("Or32")!;
            or32.Body.Instructions.Any(i => i.OpCode.Code == Code.Or).ShouldBeFalse();
            or32.Body.Instructions.Any(i => i.OpCode.Code == Code.Xor).ShouldBeTrue();
            or32.Body.Instructions.Any(i => i.OpCode.Code == Code.And).ShouldBeTrue();

            var and32 = mathType.FindMethod("And32")!;
            and32.Body.Instructions.Any(i => i.OpCode.Code == Code.And).ShouldBeFalse();
            and32.Body.Instructions.Any(i => i.OpCode.Code == Code.Or).ShouldBeTrue();
            and32.Body.Instructions.Any(i => i.OpCode.Code == Code.Sub).ShouldBeTrue();

            // Non-Int32 and checked methods must remain completely untouched by Int32 MBA.
            foreach (var untouchedName in new[] { "Add64", "Sub64", "AddDouble", "SubFloat", "AddNative", "CheckedAdd", "CheckedSub" })
            {
                var untouched = mathType.FindMethod(untouchedName)!;
                untouched.Body.Variables.ShouldBeEmpty($"{untouchedName} must not receive MBA temp locals");
            }

            mathType.FindMethod("CheckedAdd")!.Body.Instructions.Any(i => i.OpCode.Code == Code.Add_Ovf).ShouldBeTrue();
            mathType.FindMethod("CheckedSub")!.Body.Instructions.Any(i => i.OpCode.Code == Code.Sub_Ovf).ShouldBeTrue();

            // With both EncryptIntegers and EnableMbaExpressions enabled, integer constants in CombinedWithConstants
            // are split between inline MBA (TickCount opaque zero) and <ConstantDecryptor> calls.
            var combinedMethod = mathType.FindMethod("CombinedWithConstants")!;
            combinedMethod.Body.Instructions.Any(i =>
                i.Operand is IMethod m && m.Name == "get_TickCount").ShouldBeTrue();
            combinedMethod.Body.Instructions.Any(i =>
                i.Operand is IMethod m && m.Name == "DecryptInt32").ShouldBeTrue();
        }

        // Runtime semantic verification across extreme 32-bit boundary values.
        var boundaryPairs = new (int X, int Y)[]
        {
            (0, 0),
            (0, -1),
            (-1, -1),
            (int.MinValue, 0),
            (0, int.MinValue),
            (int.MinValue, 1),
            (int.MinValue, -1),
            (int.MinValue, int.MinValue),
            (int.MaxValue, 0),
            (int.MaxValue, 1),
            (int.MaxValue, -1),
            (int.MaxValue, int.MinValue),
            (int.MaxValue, int.MaxValue),
            (0x12345678, unchecked((int)0x9ABCDEF0)),
            (-123456789, 987654321)
        };

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("MbaMath")!;
            var add32 = t.GetMethod("Add32")!;
            var sub32 = t.GetMethod("Sub32")!;
            var xor32 = t.GetMethod("Xor32")!;
            var or32 = t.GetMethod("Or32")!;
            var and32 = t.GetMethod("And32")!;
            var combined = t.GetMethod("CombinedWithConstants")!;
            var branched = t.GetMethod("BranchedAdd")!;
            var add64 = t.GetMethod("Add64")!;
            var sub64 = t.GetMethod("Sub64")!;
            var addDouble = t.GetMethod("AddDouble")!;
            var subFloat = t.GetMethod("SubFloat")!;
            var addNative = t.GetMethod("AddNative")!;
            var checkedAdd = t.GetMethod("CheckedAdd")!;
            var checkedSub = t.GetMethod("CheckedSub")!;
            var byRefOffset = t.GetMethod("ByRefOffset")!;

            foreach (var (x, y) in boundaryPairs)
            {
                ((int)add32.Invoke(null, [x, y])!).ShouldBe(unchecked(x + y), $"Add32({x}, {y})");
                ((int)sub32.Invoke(null, [x, y])!).ShouldBe(unchecked(x - y), $"Sub32({x}, {y})");
                ((int)xor32.Invoke(null, [x, y])!).ShouldBe(x ^ y, $"Xor32({x}, {y})");
                ((int)or32.Invoke(null, [x, y])!).ShouldBe(x | y, $"Or32({x}, {y})");
                ((int)and32.Invoke(null, [x, y])!).ShouldBe(x & y, $"And32({x}, {y})");

                var expectedCombined = unchecked((((x + 1337) ^ (y - 42)) | 0x10F0) & (x + y)) + 0x123456;
                ((int)combined.Invoke(null, [x, y])!).ShouldBe(expectedCombined);

                ((int)branched.Invoke(null, [x, y, true])!).ShouldBe(unchecked(x + 100));
                ((int)branched.Invoke(null, [x, y, false])!).ShouldBe(unchecked(y + 200));
            }

            ((long)add64.Invoke(null, [long.MaxValue, -5L])!).ShouldBe(long.MaxValue - 5L);
            ((long)sub64.Invoke(null, [long.MinValue, -1L])!).ShouldBe(long.MinValue + 1L);
            ((double)addDouble.Invoke(null, [3.25, 4.75])!).ShouldBe(8.0);
            ((float)subFloat.Invoke(null, [10.5f, 3.25f])!).ShouldBe(7.25f);
            ((nint)addNative.Invoke(null, [(nint)100, (nint)200])!).ShouldBe((nint)300);

            var tie1 = Should.Throw<TargetInvocationException>(() => checkedAdd.Invoke(null, [int.MaxValue, 1]));
            tie1.InnerException.ShouldBeOfType<OverflowException>();
            var tie2 = Should.Throw<TargetInvocationException>(() => checkedSub.Invoke(null, [int.MinValue, 1]));
            tie2.InnerException.ShouldBeOfType<OverflowException>();

            ((int)byRefOffset.Invoke(null, [new[] { 10, 20, 30 }, 2])!).ShouldBe(30);
            return 0;
        });
    }

    [Fact]
    public async Task MbaExpressions_ConstantOnlyMode_EncodesAllEligibleIntegersInlineWithoutDecryptorType()
    {
        const string source = """
            public static class ConstantsOnly
            {
                public static int A() => 111111;
                public static int B() => -222222;
                public static int C() => 333333;
                public static int D() => 444444;
                public static int Boundary() => int.MinValue;
            }
            """;

        var inputPath = CompileAssembly(source, "MbaConstOnly");
        var outputPath = Path.Combine(_dir, "MbaConstOnly.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.EncryptIntegers = false;
        settings.ConstantEncryption.EncryptLongs = false;
        settings.ConstantEncryption.EncryptFloats = false;
        settings.ConstantEncryption.EncryptDoubles = false;
        settings.ConstantEncryption.EnableMbaExpressions = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBe(5);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            obfModule.Types.Any(t => t.Name == "<ConstantDecryptor>").ShouldBeFalse();
            var t = obfModule.Types.Single(x => x.Name == "ConstantsOnly");
            foreach (var name in new[] { "A", "B", "C", "D", "Boundary" })
            {
                var m = t.FindMethod(name)!;
                m.Body.Instructions.Any(i =>
                    i.Operand is IMethod called && called.Name == "get_TickCount")
                    .ShouldBeTrue($"{name} should include the runtime TickCount opaque zero term");
            }
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("ConstantsOnly")!;
            ((int)t.GetMethod("A")!.Invoke(null, null)!).ShouldBe(111111);
            ((int)t.GetMethod("B")!.Invoke(null, null)!).ShouldBe(-222222);
            ((int)t.GetMethod("C")!.Invoke(null, null)!).ShouldBe(333333);
            ((int)t.GetMethod("D")!.Invoke(null, null)!).ShouldBe(444444);
            ((int)t.GetMethod("Boundary")!.Invoke(null, null)!).ShouldBe(int.MinValue);
            return 0;
        });
    }

    [Fact]
    public async Task MbaExpressions_SkipsAmbiguousMergePointBetweenInt32AndNativeInt()
    {
        var module = CreateEmptyModule("MbaMergeGuard");
        var holder = new TypeDefUser("Test", "Probe", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract
        };
        module.Types.Add(holder);

        var method = new MethodDefUser(
            "MixedMerge",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr, module.CorLibTypes.Boolean, module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var pushNative = Instruction.Create(OpCodes.Ldarg_1);
        var merge = Instruction.Create(OpCodes.Ldarg_1);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue_S, pushNative));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1)); // Int32
        body.Instructions.Add(Instruction.Create(OpCodes.Br_S, merge));
        body.Instructions.Add(pushNative);
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I)); // NativeInt
        body.Instructions.Add(merge);
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        holder.Methods.Add(method);

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.EncryptIntegers = false;
        settings.ConstantEncryption.EncryptLongs = false;
        settings.ConstantEncryption.EncryptFloats = false;
        settings.ConstantEncryption.EncryptDoubles = false;
        settings.ConstantEncryption.EnableMbaExpressions = true;

        var context = PipelineContext.ForAssembly(module, settings);
        var obfuscator = new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance);
        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBe(0);
        method.Body.Variables.ShouldBeEmpty();
        method.Body.Instructions.Count(i => i.OpCode.Code == Code.Add).ShouldBe(1);
    }

    [Fact]
    public async Task MbaExpressions_IsinstAndCastclassOfInt32AndCatchFilter_AreClassifiedAsObjRef_WithoutCorruptingIl()
    {
        var module = CreateEmptyModule("MbaIsinstObjRef");
        var holder = new TypeDefUser("Test", "Probe", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract
        };
        module.Types.Add(holder);

        var intTypeRef = module.CorLibTypes.Int32.ToTypeDefOrRef();

        // Synthetic stack probe: isinst System.Int32 / castclass System.Int32 / Catch(System.Int32) / Filter entry.
        var probeMethod = new MethodDefUser(
            "CheckStack",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Object, module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static);
        var probeBody = new CilBody { InitLocals = true };
        probeMethod.Body = probeBody;

        var ldarg0 = Instruction.Create(OpCodes.Ldarg_0);
        var isinst = Instruction.Create(OpCodes.Isinst, intTypeRef);
        var afterIsinst = Instruction.Create(OpCodes.Pop);
        var ldarg0ForCast = Instruction.Create(OpCodes.Ldarg_0);
        var castclass = Instruction.Create(OpCodes.Castclass, intTypeRef);
        var afterCast = Instruction.Create(OpCodes.Pop);
        var tryStart = Instruction.Create(OpCodes.Ldarg_1);
        var leaveTry = Instruction.Create(OpCodes.Leave_S, Instruction.Create(OpCodes.Ldarg_1));
        var retAnchor = (Instruction)leaveTry.Operand;

        var filterStart = Instruction.Create(OpCodes.Pop);
        var filterPush = Instruction.Create(OpCodes.Ldc_I4_1);
        var filterEnd = Instruction.Create(OpCodes.Endfilter);
        var handlerStart = Instruction.Create(OpCodes.Pop);
        var handlerLeave = Instruction.Create(OpCodes.Leave_S, retAnchor);
        var handlerEnd = retAnchor;
        var ret = Instruction.Create(OpCodes.Ret);

        probeBody.Instructions.Add(ldarg0);
        probeBody.Instructions.Add(isinst);
        probeBody.Instructions.Add(afterIsinst);
        probeBody.Instructions.Add(ldarg0ForCast);
        probeBody.Instructions.Add(castclass);
        probeBody.Instructions.Add(afterCast);
        probeBody.Instructions.Add(tryStart);
        probeBody.Instructions.Add(leaveTry);
        probeBody.Instructions.Add(filterStart);
        probeBody.Instructions.Add(filterPush);
        probeBody.Instructions.Add(filterEnd);
        probeBody.Instructions.Add(handlerStart);
        probeBody.Instructions.Add(handlerLeave);
        probeBody.Instructions.Add(handlerEnd);
        probeBody.Instructions.Add(ret);

        probeBody.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter)
        {
            TryStart = tryStart,
            TryEnd = filterStart,
            FilterStart = filterStart,
            HandlerStart = handlerStart,
            HandlerEnd = handlerEnd
        });

        var catchBodyMethod = new MethodDefUser(
            "CatchInt",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static);
        var cb = new CilBody { InitLocals = true };
        catchBodyMethod.Body = cb;
        var cTryStart = Instruction.Create(OpCodes.Ldc_I4_1);
        var cAfter = Instruction.Create(OpCodes.Ldc_I4_2);
        var cLeaveTry = Instruction.Create(OpCodes.Leave_S, cAfter);
        var cCatchStart = Instruction.Create(OpCodes.Pop);
        var cCatchLeave = Instruction.Create(OpCodes.Leave_S, cAfter);
        var cRet = Instruction.Create(OpCodes.Ret);
        cb.Instructions.Add(cTryStart);
        cb.Instructions.Add(Instruction.Create(OpCodes.Pop));
        cb.Instructions.Add(cLeaveTry);
        cb.Instructions.Add(cCatchStart);
        cb.Instructions.Add(cCatchLeave);
        cb.Instructions.Add(cAfter);
        cb.Instructions.Add(cRet);
        cb.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = intTypeRef,
            TryStart = cTryStart,
            TryEnd = cCatchStart,
            HandlerStart = cCatchStart,
            HandlerEnd = cAfter
        });

        holder.Methods.Add(probeMethod);
        holder.Methods.Add(catchBodyMethod);

        var probeStates = ConstantEncryptionObfuscator.AnalyzeStackTypes(probeMethod).ShouldNotBeNull();
        var afterIsinstIdx = probeBody.Instructions.IndexOf(afterIsinst);
        var afterCastIdx = probeBody.Instructions.IndexOf(afterCast);
        var filterStartIdx = probeBody.Instructions.IndexOf(filterStart);
        var handlerStartIdx = probeBody.Instructions.IndexOf(handlerStart);
        probeStates[afterIsinstIdx].ShouldBe([ConstantEncryptionObfuscator.StackSlotType.ObjRef]);
        probeStates[afterCastIdx].ShouldBe([ConstantEncryptionObfuscator.StackSlotType.ObjRef]);
        probeStates[filterStartIdx].ShouldBe([ConstantEncryptionObfuscator.StackSlotType.ObjRef]);
        probeStates[handlerStartIdx].ShouldBe([ConstantEncryptionObfuscator.StackSlotType.ObjRef]);

        var catchStates = ConstantEncryptionObfuscator.AnalyzeStackTypes(catchBodyMethod).ShouldNotBeNull();
        var catchHandlerIdx = cb.Instructions.IndexOf(cCatchStart);
        catchStates[catchHandlerIdx].ShouldBe([ConstantEncryptionObfuscator.StackSlotType.ObjRef]);

        // Also compile and execute real C# using `is int` (isinst System.Int32), `(int?)`, and `when` filters with MBA enabled.
        const string source = """
            using System;

            public static class BoxCheck
            {
                public static int Evaluate(object value, int delta)
                {
                    int acc = value is int ? ((int)value + delta) : (delta ^ 0x55);
                    if (value is int?)
                    {
                        acc += 7;
                    }

                    try
                    {
                        if (delta < -1000)
                            throw new InvalidOperationException();
                        return acc + 3;
                    }
                    catch (Exception) when (delta == -999)
                    {
                        return -1;
                    }
                }
            }
            """;

        var inputPath = CompileAssembly(source, "BoxCheckMba");
        var outputPath = Path.Combine(_dir, "BoxCheckMba.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.EncryptIntegers = false;
        settings.ConstantEncryption.EncryptLongs = false;
        settings.ConstantEncryption.EncryptFloats = false;
        settings.ConstantEncryption.EncryptDoubles = false;
        settings.ConstantEncryption.EnableMbaExpressions = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(0);

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("BoxCheck")!;
            ((int)t.GetMethod("Evaluate")!.Invoke(null, [10, 5])!).ShouldBe(25);
            ((int)t.GetMethod("Evaluate")!.Invoke(null, ["nope", 5])!).ShouldBe((5 ^ 0x55) + 3);
            ((int)t.GetMethod("Evaluate")!.Invoke(null, [null, 5])!).ShouldBe((5 ^ 0x55) + 3);
            return 0;
        });
    }

    #endregion

    #region OBF-034: Distributed Inline String Decoding

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task InlineStrings_DistributesDecodersWithZeroCentralTableAndZeroAes_AndRunsAcrossProfiles(
        RuntimeProfile profile)
    {
        const string source = """
            public static class InlineStringsSample
            {
                public static string ShortA() => "AlphaSecret";
                public static string ShortA_Dup() => "AlphaSecret";
                public static string ShortB() => "BetaSecret";
                public static string UnicodeAndSurrogates() => "héllo • 世界 • 🚀 • Ω • A\uD800B";
                public static string LongText() =>
                    "This is a much longer string exceeding twenty-four characters to exercise the loop decoder path cleanly!";
                public static string BranchTarget(bool flag) => flag ? "BranchTrueLiteral" : "BranchFalseLiteral";
            }
            """;

        var inputPath = CompileAssembly(source, $"InlineStr_{profile}");
        var outputPath = Path.Combine(_dir, $"InlineStr_{profile}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Aes256; // Even with Aes256 selected, InlineStrings must emit zero Aes!
        settings.StringEncryption.InlineStrings = true;
        settings.StringEncryption.EncryptResourceStrings = true;
        settings.StringEncryption.MinStringLength = 3;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.StringsEncrypted.ShouldBe(7);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            // Zero central <StringDecryptor>, zero Aes references, zero plaintext ldstr anywhere in module.
            obfModule.Types.Any(t => t.Name == "<StringDecryptor>").ShouldBeFalse();
            obfModule.GetTypeRefs().Any(tr => tr.FullName.Contains("Cryptography.Aes", StringComparison.Ordinal)).ShouldBeFalse();

            var inlineTypes = obfModule.Types
                .Where(t => t.Namespace.String == "Obfy.Runtime" && t.Name.String.StartsWith("<StrInline", StringComparison.Ordinal))
                .ToList();
            inlineTypes.Count.ShouldBe(4);

            var decoderMethods = inlineTypes.SelectMany(t => t.Methods).ToList();
            // 6 unique literals ("AlphaSecret" deduplicated).
            decoderMethods.Count.ShouldBe(6);
            decoderMethods.ShouldAllBe(m => m.Name.String.StartsWith("<S", StringComparison.Ordinal));
            decoderMethods.ShouldAllBe(m => !m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr));

            var sampleType = obfModule.Types.Single(t => t.Name == "InlineStringsSample");
            foreach (var m in sampleType.Methods.Where(m => m.HasBody))
            {
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse($"{m.Name} leaked plaintext ldstr");
            }

            // Identical literal "AlphaSecret" must call the exact same <S{n}> method.
            var callA = sampleType.FindMethod("ShortA")!.Body.Instructions
                .Single(i => i.OpCode == OpCodes.Call).Operand as IMethod;
            var callADup = sampleType.FindMethod("ShortA_Dup")!.Body.Instructions
                .Single(i => i.OpCode == OpCodes.Call).Operand as IMethod;
            ReferenceEquals(callA, callADup).ShouldBeTrue();
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("InlineStringsSample")!;
            ((string)t.GetMethod("ShortA")!.Invoke(null, null)!).ShouldBe("AlphaSecret");
            ((string)t.GetMethod("ShortA_Dup")!.Invoke(null, null)!).ShouldBe("AlphaSecret");
            ((string)t.GetMethod("ShortB")!.Invoke(null, null)!).ShouldBe("BetaSecret");
            ((string)t.GetMethod("UnicodeAndSurrogates")!.Invoke(null, null)!).ShouldBe("héllo • 世界 • 🚀 • Ω • A\uD800B");
            ((string)t.GetMethod("LongText")!.Invoke(null, null)!).ShouldBe(
                "This is a much longer string exceeding twenty-four characters to exercise the loop decoder path cleanly!");
            ((string)t.GetMethod("BranchTarget")!.Invoke(null, [true])!).ShouldBe("BranchTrueLiteral");
            ((string)t.GetMethod("BranchTarget")!.Invoke(null, [false])!).ShouldBe("BranchFalseLiteral");
            return 0;
        });
    }

    [Fact]
    public async Task InlineStrings_CombinedWithControlFlowAndRenaming_ExecutesCleanly_AndSupportsResources()
    {
        const string source = """
            using System.Reflection;
            using System.Resources;

            public static class ResourceAndInline
            {
                public static string GetCode() => "Inline-Combined-Token-991";
                public static string GetRes()
                {
                    var rm = new ResourceManager("InlineRes.Strings", Assembly.GetExecutingAssembly());
                    return rm.GetString("Greeting") ?? "";
                }
            }
            """;

        var resBytes = BuildResources(("Greeting", "Encrypted-Resource-Hello"));
        var resDesc = new ResourceDescription("InlineRes.Strings.resources", () => new MemoryStream(resBytes), isPublic: true);
        var inputPath = CompileAssembly(source, "InlineCombined", OutputKind.DynamicallyLinkedLibrary, null, resDesc);
        var outputPath = Path.Combine(_dir, "InlineCombined.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = RuntimeProfile.Default;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.StringEncryption.InlineStrings = true;
        settings.StringEncryption.EncryptResourceStrings = true;
        settings.StringEncryption.MinStringLength = 3;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Combined;
        settings.ControlFlow.Intensity = 100;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            // Helpers registered with RuntimeHelperOptions.Default get renamed out of Obfy.Runtime.
            obfModule.Types.Any(t => t.Name.String.StartsWith("<StrInline", StringComparison.Ordinal)).ShouldBeFalse();
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("ResourceAndInline")!;
            ((string)t.GetMethod("GetCode")!.Invoke(null, null)!).ShouldBe("Inline-Combined-Token-991");
            ((string)t.GetMethod("GetRes")!.Invoke(null, null)!).ShouldBe("Encrypted-Resource-Hello");
            return 0;
        });
    }

    #endregion

    #region OBF-036: Overload Induction Renaming

    [Fact]
    public async Task OverloadInduction_ReusesNamesAcrossDistinctSignatures_SeparatesSameSignatures_AndAvoidsCollisions()
    {
        const string source = """
            using System;
            using System.Reflection;

            public class BaseClass
            {
                private int _fieldCollision;
                public int PropCollision { get; set; }
                public event Action? EventCollision;

                public virtual int VirtualKeep(int x) => x + 100;

                [Obfuscation(Exclude = true)]
                public int ExcludedKeep(int x) => x + 200;

                public int Foo(int a) { _fieldCollision = a; EventCollision?.Invoke(); return _fieldCollision + 1; }
                public int Bar(string s) => s.Length + 2;
                public int Baz(int a, string s) => a + s.Length + 3;

                // Same parameter signature (int) -> MUST get distinct names, even if static vs instance or generic!
                public static int StaticSameSig(int a) => a + 4;

                public T GenOne<T>(T value) => value;
                public U GenSameSig<U>(U value) => value;
                public T GenTwo<T, U>(T value) => value;

                public int CallAll() =>
                    Foo(1) + Bar("ab") + Baz(2, "cde") + StaticSameSig(3) +
                    GenOne(4) + GenSameSig(5) + GenTwo<int, string>(6) +
                    VirtualKeep(7) + ExcludedKeep(8) + PropCollision;
            }

            public class DerivedClass : BaseClass
            {
                public override int VirtualKeep(int x) => x + 1000;

                [Obfuscation(Exclude = true)]
                public string DerivedExcluded(string s) => s + "!";

                public int Alpha(int a) => a + 10;
                public int Beta(string s) => s.Length + 20;

                public int RunDerived() => Alpha(1) + Beta("xy") + CallAll() + DerivedExcluded("ok").Length;
            }

            public static class EntryRunner
            {
                public static int Execute() => new DerivedClass { PropCollision = 9 }.RunDerived();
            }
            """;

        var expected = WithLoadedAssembly(
            CompileAssembly(source, "OverloadExpected"),
            asm => (int)asm.GetType("EntryRunner")!.GetMethod("Execute")!.Invoke(null, null)!);

        var inputPath = CompileAssembly(source, "OverloadInput");
        var outputPath = Path.Combine(_dir, "OverloadInput.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;
        settings.SymbolRenaming.RenameProperties = true;
        settings.SymbolRenaming.RenameEvents = true;
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.SymbolRenaming.OverloadInduction = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Verify exact overload-induced names in SymbolMap and IL metadata.
        string MapKey(string contains) => result.SymbolMap.Keys.Single(k => k.Contains(contains, StringComparison.Ordinal));

        var fooNew = result.SymbolMap[MapKey("BaseClass.Foo(")];
        var barNew = result.SymbolMap[MapKey("BaseClass.Bar(")];
        var bazNew = result.SymbolMap[MapKey("BaseClass.Baz(")];
        var genOneNew = result.SymbolMap[MapKey("BaseClass.GenOne(")];
        var genTwoNew = result.SymbolMap[MapKey("BaseClass.GenTwo(")];

        // Distinct parameter signatures share the exact same short name!
        barNew.ShouldBe(fooNew);
        bazNew.ShouldBe(fooNew);
        genOneNew.ShouldBe(fooNew);
        genTwoNew.ShouldBe(fooNew);

        // Same parameter signatures MUST get distinct names!
        var staticSameSigNew = result.SymbolMap[MapKey("BaseClass.StaticSameSig(")];
        staticSameSigNew.ShouldNotBe(fooNew);

        var genSameSigNew = result.SymbolMap[MapKey("BaseClass.GenSameSig(")];
        genSameSigNew.ShouldNotBe(genOneNew);

        // Derived class also reuses the short pool and stays distinct from unrenamed base/derived methods.
        var alphaNew = result.SymbolMap[MapKey("DerivedClass.Alpha(")];
        var betaNew = result.SymbolMap[MapKey("DerivedClass.Beta(")];
        alphaNew.ShouldBe(betaNew);
        alphaNew.ShouldNotBe("VirtualKeep");
        alphaNew.ShouldNotBe("ExcludedKeep");
        alphaNew.ShouldNotBe("DerivedExcluded");
        fooNew.ShouldNotBe("VirtualKeep");
        fooNew.ShouldNotBe("ExcludedKeep");
        fooNew.ShouldNotBe("DerivedExcluded");

        // No collision with fields/properties/events on BaseClass.
        var fieldNew = result.SymbolMap["Field:BaseClass._fieldCollision"];
        var propNew = result.SymbolMap["Property:BaseClass.PropCollision"];
        var evtNew = result.SymbolMap["Event:BaseClass.EventCollision"];
        fooNew.ShouldNotBe(fieldNew);
        fooNew.ShouldNotBe(propNew);
        fooNew.ShouldNotBe(evtNew);

        // Runtime execution matches unprotected output identically.
        var entryTypeNew = result.SymbolMap["Type:EntryRunner"];
        var executeNew = result.SymbolMap[MapKey("EntryRunner.Execute(")];
        WithLoadedAssembly(outputPath, asm =>
        {
            var actual = (int)asm.GetType(entryTypeNew)!.GetMethod(executeNew)!.Invoke(null, null)!;
            actual.ShouldBe(expected);
            return 0;
        });
    }

    [Fact]
    public async Task OverloadInduction_DifferingOnlyInReturnTypeOrByRefDirection_GetsDistinctNames()
    {
        var module = CreateEmptyModule("OverloadSigSafety");
        var type = new TypeDefUser("Demo", "Box", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        module.Types.Add(type);

        // Two methods differing ONLY in return type: int M1(int) vs string M2(int).
        var m1 = new MethodDefUser("M1", MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static);
        m1.Body = new CilBody();
        m1.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        m1.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var m2 = new MethodDefUser("M2", MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static);
        m2.Body = new CilBody();
        m2.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        m2.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // Two methods differing only in modreq/direction on ref int vs in int.
        var byRefInt = new ByRefSig(module.CorLibTypes.Int32);
        var inModifier = new CModReqdSig(
            new TypeRefUser(module, "System.Runtime.InteropServices", "InAttribute", module.CorLibTypes.AssemblyRef),
            byRefInt);

        var mRef = new MethodDefUser("ByRefOp", MethodSig.CreateStatic(module.CorLibTypes.Void, byRefInt),
            MethodAttributes.Public | MethodAttributes.Static);
        mRef.Body = new CilBody();
        mRef.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var mIn = new MethodDefUser("InOp", MethodSig.CreateStatic(module.CorLibTypes.Void, inModifier),
            MethodAttributes.Public | MethodAttributes.Static);
        mIn.Body = new CilBody();
        mIn.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        type.Methods.Add(m1);
        type.Methods.Add(m2);
        type.Methods.Add(mRef);
        type.Methods.Add(mIn);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameTypes = false;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.OverloadInduction = true;

        var context = PipelineContext.ForAssembly(module, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        m1.Name.String.ShouldNotBe(m2.Name.String);
        mRef.Name.String.ShouldNotBe(mIn.Name.String);
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task OverloadInduction_WorksAcrossAotAndWasmProfiles_AndAssignsSlotA(RuntimeProfile profile)
    {
        const string source = """
            public static class Workload
            {
                public static int Foo(int a) => a + 1;
                public static int Bar(string s) => s.Length + 2;
                public static int Baz(int a, string s) => a + s.Length + 3;
                public static int Dup(int a) => a + 4;
                public static int Run() => Foo(1) + Bar("x") + Baz(2, "yy") + Dup(3);
            }
            """;

        var inputPath = CompileAssembly(source, $"Overload_{profile}");
        var outputPath = Path.Combine(_dir, $"Overload_{profile}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameTypes = false;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.SymbolRenaming.OverloadInduction = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        string KeyFor(string name) => result.SymbolMap.Keys.Single(k => k.Contains($"Workload.{name}(", StringComparison.Ordinal));
        result.SymbolMap[KeyFor("Foo")].ShouldBe("a");
        result.SymbolMap[KeyFor("Bar")].ShouldBe("a");
        result.SymbolMap[KeyFor("Baz")].ShouldBe("a");
        result.SymbolMap[KeyFor("Dup")].ShouldBe("b");

        var runName = result.SymbolMap[KeyFor("Run")];
        WithLoadedAssembly(outputPath, asm =>
        {
            ((int)asm.GetType("Workload")!.GetMethod(runName, Type.EmptyTypes)!.Invoke(null, null)!).ShouldBe(19);
            return 0;
        });
    }

    [Fact]
    public void OverloadInduction_ClosedSet_AvoidsUnrenamedMethodNamesAcrossBaseAndDerivedModules()
    {
        const string libSource = """
            using System.Reflection;

            public class SharedBase
            {
                [Obfuscation(Exclude = true)]
                public int b(int x) => x + 1;

                public int BaseSecret(int x) => x + 2;
                public int BaseText(string s) => s.Length + 3;
            }
            """;

        const string appSource = """
            using System.Reflection;

            public class AppDerived : SharedBase
            {
                [Obfuscation(Exclude = true)]
                public int c(int x) => x + 4;

                public int DerivedSecret(int x) => x + 5;
                public int DerivedText(string s) => s.Length + 6;
                public int Compute() => b(1) + c(2) + BaseSecret(3) + BaseText("hi") + DerivedSecret(4) + DerivedText("ok");
            }
            """;

        var libPath = CompileAssembly(libSource, "ClosedOverloadLib");
        var appPath = CompileAssembly(appSource, "ClosedOverloadApp", OutputKind.DynamicallyLinkedLibrary, [libPath]);

        var modCtx = ModuleDef.CreateModuleContext();
        var resolver = (AssemblyResolver)modCtx.AssemblyResolver;
        resolver.PostSearchPaths.Add(_dir);
        using var libMod = ModuleDefMD.Load(File.ReadAllBytes(libPath), modCtx);
        libMod.Location = libPath;
        resolver.AddToCache(libMod);
        using var appMod = ModuleDefMD.Load(File.ReadAllBytes(appPath), modCtx);
        appMod.Location = appPath;
        resolver.AddToCache(appMod);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameTypes = false;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.OverloadInduction = true;

        var libCtx = PipelineContext.ForAssembly(libMod, settings);
        var appCtx = PipelineContext.ForAssembly(appMod, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        renamer.RenameClosedSet([(libMod, settings, libCtx), (appMod, settings, appCtx)]);

        var baseType = libMod.Types.Single(t => t.Name == "SharedBase");
        var derivedType = appMod.Types.Single(t => t.Name == "AppDerived");

        // Neither Base nor Derived methods can collide with excluded "b" or "c".
        var baseSecret = baseType.Methods.Single(m => m.DeclaringType == baseType && m.ReturnType.ElementType == ElementType.I4 && m.Name != "b" && m.Parameters.Count == 2 && m.Parameters[1].Type.ElementType == ElementType.I4);
        baseSecret.Name.String.ShouldNotBe("b");
        baseSecret.Name.String.ShouldNotBe("c");
        foreach (var m in derivedType.Methods.Where(m => !m.IsConstructor && m.Name != "c"))
        {
            m.Name.String.ShouldNotBe("b");
            m.Name.String.ShouldNotBe("c");
        }

        var libOut = Path.Combine(_dir, "ClosedOverloadLib.obf.dll");
        var appOut = Path.Combine(_dir, "ClosedOverloadApp.obf.dll");
        libMod.Write(libOut);
        appMod.Write(appOut);

        var computeName = appCtx.SymbolMap[appCtx.SymbolMap.Keys.Single(k => k.Contains("AppDerived.Compute(", StringComparison.Ordinal))];
        WithLoadedAssembly(appOut, asm =>
        {
            var instance = Activator.CreateInstance(asm.GetType("AppDerived")!)!;
            ((int)asm.GetType("AppDerived")!.GetMethod(computeName, Type.EmptyTypes)!.Invoke(instance, null)!).ShouldBe(2 + 6 + 5 + 5 + 9 + 8);
            return 0;
        }, libOut);
    }

    [Fact]
    public async Task OverloadInduction_UnresolvedBclTypeRefsAcrossNetstandardAndSystemRuntime_NeverCollide()
    {
        var module = CreateEmptyModule("OverloadBclForward");
        var type = new TypeDefUser("Demo", "Host", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.BeforeFieldInit
        };
        module.Types.Add(type);

        var netstandardRef = new AssemblyRefUser("netstandard", new Version(2, 1, 0, 0));
        var systemRuntimeRef = new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0));
        var netstandardGuid = new ValueTypeSig(new TypeRefUser(module, "System", "Guid", netstandardRef));
        var systemRuntimeGuid = new ValueTypeSig(new TypeRefUser(module, "System", "Guid", systemRuntimeRef));

        var m1 = new MethodDefUser("First", MethodSig.CreateStatic(module.CorLibTypes.Void, netstandardGuid),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        m1.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var m2 = new MethodDefUser("Second", MethodSig.CreateStatic(module.CorLibTypes.Void, systemRuntimeGuid),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        m2.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        type.Methods.Add(m1);
        type.Methods.Add(m2);

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.RenameTypes = false;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.OverloadInduction = true;

        var context = PipelineContext.ForAssembly(module, settings);
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        var result = await renamer.ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        m1.Name.String.ShouldNotBe(m2.Name.String);
    }

    #endregion

    #region OBF-031: StripAssemblyMetadata

    [Fact]
    public async Task StripAssemblyMetadata_StripsAllInformationalAttributes_WhenEnabled_AndRespectsExclusions()
    {
        const string source = """
            using System.Reflection;

            [assembly: AssemblyCompany("Acme Widgets Inc.")]
            [assembly: AssemblyProduct("Acme Flagship")]
            [assembly: AssemblyConfiguration("Release")]
            [assembly: AssemblyInformationalVersion("9.8.7-rc.1+sha")]
            [assembly: AssemblyDescription("Sensitive internal description")]
            [assembly: AssemblyCopyright("Copyright (c) Acme")]
            [assembly: AssemblyTrademark("Acme TM")]
            [assembly: AssemblyMetadata("BuildHost", "secret-ci-node-04")]
            [assembly: AssemblyVersion("2.3.4.5")]
            [assembly: AssemblyFileVersion("2.3.4.5")]

            public static class MetaProbe
            {
                public static int Ping() => 42;
            }
            """;

        var inputPath = CompileAssembly(source, "MetaStripProbe");

        // 1. Default StripAssemblyMetadata = false keeps all 8 attributes intact.
        var keptPath = Path.Combine(_dir, "MetaStripProbe.kept.dll");
        var keepSettings = CoreServicesTestSupport.AllOff();
        keepSettings.Metadata.StripAssemblyMetadata = false;
        using (var container = CoreServicesTestSupport.BuildContainer())
        {
            var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, keptPath, keepSettings);
            res.Success.ShouldBeTrue(res.ErrorMessage);
        }

        using (var keptMod = ModuleDefMD.Load(File.ReadAllBytes(keptPath)))
        {
            var attrs = keptMod.Assembly.CustomAttributes.Select(a => a.TypeFullName).ToHashSet();
            attrs.ShouldContain("System.Reflection.AssemblyCompanyAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyProductAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyConfigurationAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyInformationalVersionAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyDescriptionAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyCopyrightAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyTrademarkAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyMetadataAttribute");
        }

        // 2. StripAssemblyMetadata = true strips all 8 while keeping AssemblyFileVersionAttribute.
        var strippedPath = Path.Combine(_dir, "MetaStripProbe.stripped.dll");
        var stripSettings = CoreServicesTestSupport.AllOff();
        stripSettings.Metadata.StripAssemblyMetadata = true;
        using (var container = CoreServicesTestSupport.BuildContainer())
        {
            var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, strippedPath, stripSettings);
            res.Success.ShouldBeTrue(res.ErrorMessage);
            res.Statistics.MetadataItemsRemoved.ShouldBe(8);
        }

        using (var strippedMod = ModuleDefMD.Load(File.ReadAllBytes(strippedPath)))
        {
            var attrs = strippedMod.Assembly.CustomAttributes.Select(a => a.TypeFullName).ToHashSet();
            attrs.ShouldNotContain("System.Reflection.AssemblyCompanyAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyProductAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyConfigurationAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyInformationalVersionAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyDescriptionAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyCopyrightAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyTrademarkAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyMetadataAttribute");
            attrs.ShouldContain("System.Reflection.AssemblyFileVersionAttribute");
        }

        // 3. Honors exclusions.Attributes.
        var excludedPath = Path.Combine(_dir, "MetaStripProbe.excluded.dll");
        var exclSettings = CoreServicesTestSupport.AllOff();
        exclSettings.Metadata.StripAssemblyMetadata = true;
        exclSettings.Exclusions.Attributes.Add("AssemblyCompanyAttribute");
        using (var container = CoreServicesTestSupport.BuildContainer())
        {
            var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, excludedPath, exclSettings);
            res.Success.ShouldBeTrue(res.ErrorMessage);
            res.Statistics.MetadataItemsRemoved.ShouldBe(7);
        }

        using (var exclMod = ModuleDefMD.Load(File.ReadAllBytes(excludedPath)))
        {
            var attrs = exclMod.Assembly.CustomAttributes.Select(a => a.TypeFullName).ToHashSet();
            attrs.ShouldContain("System.Reflection.AssemblyCompanyAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyProductAttribute");
            attrs.ShouldNotContain("System.Reflection.AssemblyInformationalVersionAttribute");
        }
    }

    #endregion
}
