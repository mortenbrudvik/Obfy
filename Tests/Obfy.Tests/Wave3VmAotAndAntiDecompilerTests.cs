using System.Reflection;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Core.Virtualization;
using Obfy.Tests.CoreServices;
using Obfy.Tests.Virtualization;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Wave 3B tests covering:
/// - OBF-033: Reflection-free static-dispatch VM across Default, NativeAot, UnityIl2Cpp, and BlazorWasm profiles
/// - OBF-016: VM _xorKey integrity binding to AntiTamper _bridge / UnmaskKey
/// - OBF-026: Live-method AntiDecompiler ECMA-335 filter/switch confusion preserving exact execution
/// </summary>
public sealed class Wave3VmAotAndAntiDecompilerTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave3b");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    private const string StaticDispatchFixtureSource = """
        using System;
        using System.Collections;

        namespace Wave3Fixtures
        {
            public enum SampleByteEnum : byte
            {
                None = 0,
                Alpha = 5,
                Beta = 9
            }

            public class BaseAnimal
            {
                public static int SharedCounter;
                public string Label;
                public SampleByteEnum Kind;

                public BaseAnimal(string label, SampleByteEnum kind)
                {
                    Label = label;
                    Kind = kind;
                }

                public virtual string Describe(int count) =>
                    string.Concat(string.Concat(Label, ":", Convert.ToString(count)), ":", Convert.ToString((int)Kind));
            }

            public class DerivedDog : BaseAnimal
            {
                public int BarkPower;

                public DerivedDog(string label, SampleByteEnum kind, int power)
                    : base(label, kind)
                {
                    BarkPower = power;
                }

                public override string Describe(int count) =>
                    string.Concat("DOG:", Label, ":", Convert.ToString(count + BarkPower));
            }

            public static class VmExercise
            {
                private static int AddScaled(int x, int y) => (x * 2) + y;

                public static int CallStaticAndMath(int a, int b)
                {
                    int first = AddScaled(a, b);
                    int second = AddScaled(first, 3);
                    return second - a;
                }

                public static string DispatchVirtualAndDirect(int power)
                {
                    BaseAnimal.SharedCounter = power + 10;
                    var dog = new DerivedDog("Rex", SampleByteEnum.Beta, power);
                    dog.BarkPower = dog.BarkPower + 2;
                    dog.Kind = SampleByteEnum.Alpha;
                    BaseAnimal poly = dog;
                    string virt = poly.Describe(4);
                    return string.Concat(
                        string.Concat(virt, "|s=", Convert.ToString(BaseAnimal.SharedCounter)),
                        "|k=",
                        Convert.ToString((int)dog.Kind));
                }

                public static string ArrayAndCastOps(int length, object maybeDog)
                {
                    var nums = new int[length];
                    nums[0] = 10;
                    if (length > 1)
                        nums[1] = 25;

                    var boxedEnums = new object[2];
                    boxedEnums[1] = SampleByteEnum.Beta;

                    var labels = new string[2];
                    labels[0] = "ok";

                    bool isDog = maybeDog is DerivedDog;
                    if (isDog)
                    {
                        var cast = (DerivedDog)maybeDog;
                        return string.Concat(string.Concat(labels[0], ":", cast.Label), ":", Convert.ToString(nums[0] + (int)(SampleByteEnum)boxedEnums[1]!));
                    }

                    return string.Concat("not-dog:", Convert.ToString(nums[0] + (int)(SampleByteEnum)boxedEnums[1]!));
                }

                public static string CastStrict(object value)
                {
                    if (value == null)
                        return "<null>";
                    var cast = (DerivedDog)value;
                    return cast.Label;
                }

                public static string BoxUnboxAndGenericList(int seed, object boxedMode)
                {
                    object boxedNum = seed + 3;
                    var unboxedMode = (int)(SampleByteEnum)boxedMode;
                    var unboxedNum = (int)boxedNum;
                    object reboxedEnum = unboxedMode == (int)SampleByteEnum.Alpha ? (object)SampleByteEnum.Alpha : SampleByteEnum.Beta;

                    var list = new ArrayList();
                    list.Add((object)unboxedNum);
                    list.Add(reboxedEnum);
                    return string.Concat(
                        string.Concat(Convert.ToString(list.Count), ":", Convert.ToString((int)list[0]!)),
                        ":",
                        Convert.ToString((int)(SampleByteEnum)list[1]!));
                }
            }
        }
        """;

    [Fact]
    public async Task StaticDispatchVm_DefaultProfile_PopulatesDirectSwitchDispatchers_AndExecutesAllOpcodes()
    {
        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "StaticDefaultLib", StaticDispatchFixtureSource);
        var outputPath = Path.Combine(_dir, "StaticDefaultLib.obf.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.Default,
            Virtualization = { Enabled = true, MaxMethods = 64 },
            SymbolRenaming = { Enabled = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var vmType = obfModule.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            AssertHasSwitch(vmType, "TryInvokeDirect");
            AssertHasSwitch(vmType, "TryNewobjDirect");
            AssertHasSwitch(vmType, "TryReadFieldDirect");
            AssertHasSwitch(vmType, "TryWriteFieldDirect");
            AssertHasSwitch(vmType, "TryNewarrDirect");
            AssertHasSwitch(vmType, "TryIsinstDirect");
            AssertHasSwitch(vmType, "TryCastclassDirect");
            AssertHasSwitch(vmType, "TryBoxDirect");
            AssertHasSwitch(vmType, "TryUnboxAnyDirect");
        }

        AssertStaticDispatchFixtureRuntime(outputPath);
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task StaticDispatchVm_RestrictedProfiles_EmitZeroReflectionAndExecuteIdentically(RuntimeProfile profile)
    {
        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"StaticAot_{profile}", StaticDispatchFixtureSource);
        var outputPath = Path.Combine(_dir, $"StaticAot_{profile}.obf.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            Virtualization = { Enabled = true, MaxMethods = 64 },
            SymbolRenaming = { Enabled = false }
        };

        RuntimeProfileGating.AllowsManagedVm(profile).ShouldBeTrue();
        var warnings = new List<string>();
        RuntimeProfileGating.Apply(settings, warnings);
        settings.Virtualization.Enabled.ShouldBeTrue();

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var vmType = obfModule.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var runMethod = vmType.FindMethod("Run").ShouldNotBeNull();

            var exerciseType = obfModule.Types.Single(t => t.FullName == "Wave3Fixtures.VmExercise");
            var skips = string.Join("; ", result.SkippedItems.Select(s => $"{s.ItemName}={s.Details}"));
            exerciseType.FindMethod("CallStaticAndMath")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && i.Operand == runMethod)
                .ShouldBeTrue(skips);
            exerciseType.FindMethod("DispatchVirtualAndDirect")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && i.Operand == runMethod)
                .ShouldBeTrue(skips);
            exerciseType.FindMethod("ArrayAndCastOps")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && i.Operand == runMethod)
                .ShouldBeTrue(skips);
            exerciseType.FindMethod("BoxUnboxAndGenericList")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && i.Operand == runMethod)
                .ShouldBeTrue(skips);

            AssertVmTypeHasNoDynamicReflectionCalls(vmType);
        }

        AssertStaticDispatchFixtureRuntime(outputPath);
    }

    [Fact]
    public async Task StaticDispatchVm_NativeAot_SkipsInaccessiblePrivateCrossTypeTargetsSafely()
    {
        const string source = """
            namespace PrivateTargetFixture
            {
                public static class Host
                {
                    private static class SecretVault
                    {
                        private static readonly bool AlwaysFalse = false;

                        internal static int HiddenMethod()
                        {
                            try
                            {
                                return 99;
                            }
                            catch (System.Exception) when (AlwaysFalse)
                            {
                                return -1;
                            }
                        }
                    }

                    public static int CallsAccessibleMethod(int x) => (x * 3) + 1;

                    public static int CallsInaccessiblePrivateMethod() => SecretVault.HiddenMethod() + 1;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "PrivateSkipLib", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath));
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.NativeAot,
            Virtualization = { Enabled = true, MaxMethods = 32 },
            SymbolRenaming = { Enabled = false }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        context.SkippedItems.Any(s =>
            s.ItemName.Contains("CallsInaccessiblePrivateMethod", StringComparison.Ordinal) &&
            string.Equals(s.Details, VmSkipReasons.InaccessibleMember, StringComparison.Ordinal))
            .ShouldBeTrue();

        var host = module.Types.Single(t => t.FullName == "PrivateTargetFixture.Host");
        var run = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm").FindMethod("Run")!;
        host.FindMethod("CallsAccessibleMethod")!.Body.Instructions
            .Any(i => i.OpCode == OpCodes.Call && i.Operand == run)
            .ShouldBeTrue();
        host.FindMethod("CallsInaccessiblePrivateMethod")!.Body.Instructions
            .Any(i => i.OpCode == OpCodes.Call && i.Operand == run)
            .ShouldBeFalse();

        var outputPath = Path.Combine(_dir, "PrivateSkipLib.obf.dll");
        module.Write(outputPath);

        LoadAndInvoke(outputPath, "PrivateTargetFixture.Host", "CallsAccessibleMethod", 10).ShouldBe(31);
        LoadAndInvoke(outputPath, "PrivateTargetFixture.Host", "CallsInaccessiblePrivateMethod").ShouldBe(100);
    }

    [Fact]
    public async Task VmAntiTamperBinding_ValidOnDiskAndLoadFromStream_FailsClosedWhenVerifyPatchedToRet()
    {
        const string source = """
            namespace TamperBoundVmFixture
            {
                public static class VaultVm
                {
                    public static int Compute(int a, int b)
                    {
                        int sum = a + b;
                        int scaled = sum * 3;
                        int adjusted = scaled - 7;
                        if (adjusted < 0)
                            return -adjusted;
                        return adjusted ^ 0x15;
                    }

                    public static string Tag(string input) => "TAG:" + input.Trim() + ":OK";
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "TamperBoundVmLib", source);
        var outputPath = Path.Combine(_dir, "TamperBoundVmLib.obf.dll");
        var patchedPath = Path.Combine(_dir, "TamperBoundVmLib.ret-patched.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Protection =
            {
                AntiTamper =
                {
                    Enabled = true,
                    CheckEntryPoint = false,
                    CheckModuleInitializer = true
                }
            },
            Virtualization = { Enabled = true, MaxMethods = 32 },
            SymbolRenaming = { Enabled = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var obfBytes = File.ReadAllBytes(outputPath);
        int verifyIlStartOffset;
        using (var module = ModuleDefMD.Load(obfBytes))
        {
            var antiTamper = module.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
            antiTamper.FindField("_bridge").ShouldNotBeNull();
            var unmask = antiTamper.FindMethod("UnmaskKey").ShouldNotBeNull();
            var verify = antiTamper.FindMethod("Verify").ShouldNotBeNull();

            var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var cctor = vmType.FindStaticConstructor().ShouldNotBeNull();
            cctor.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == unmask).ShouldBeTrue();

            var vault = module.Types.Single(t => t.FullName == "TamperBoundVmFixture.VaultVm");
            var run = vmType.FindMethod("Run").ShouldNotBeNull();
            vault.FindMethod("Compute")!.Body.Instructions
                .Any(i => i.OpCode == OpCodes.Call && i.Operand == run)
                .ShouldBeTrue();

            verifyIlStartOffset = GetMethodIlStartFileOffset(module, obfBytes, verify);
        }

        // Valid execution from disk AND LoadFromStream.
        LoadAndInvoke(outputPath, "TamperBoundVmFixture.VaultVm", "Compute", 10, 5).ShouldBe(((15 * 3) - 7) ^ 0x15);
        LoadAndInvoke(outputPath, "TamperBoundVmFixture.VaultVm", "Tag", "  abc  ").ShouldBe("TAG:abc:OK");
        LoadFromStreamAndInvoke(obfBytes, "TamperBoundVmFixture.VaultVm", "Compute", 10, 5).ShouldBe(((15 * 3) - 7) ^ 0x15);
        LoadFromStreamAndInvoke(obfBytes, "TamperBoundVmFixture.VaultVm", "Tag", "  xyz  ").ShouldBe("TAG:xyz:OK");

        // Patch <AntiTamper>.Verify() first instruction to `ret` (0x2A).
        var patchedBytes = (byte[])obfBytes.Clone();
        patchedBytes[verifyIlStartOffset] = 0x2A;
        File.WriteAllBytes(patchedPath, patchedBytes);

        using (var patchedModule = ModuleDefMD.Load(patchedBytes))
        {
            var verify = patchedModule.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>").FindMethod("Verify")!;
            verify.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Ret);
        }

        var diskTie = Should.Throw<TargetInvocationException>(() =>
            LoadAndInvoke(patchedPath, "TamperBoundVmFixture.VaultVm", "Compute", 10, 5));
        diskTie.InnerException.ShouldNotBeNull();

        var streamTie = Should.Throw<TargetInvocationException>(() =>
            LoadFromStreamAndInvoke(patchedBytes, "TamperBoundVmFixture.VaultVm", "Compute", 10, 5));
        streamTie.InnerException.ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiDecompiler_LiveMethods_InjectsFilterAndSwitch_PreservesRuntimeAndDisruptsDecompiler()
    {
        const string source = """
            using System.Reflection;

            namespace AntiDecompilerLiveFixture
            {
                public static class Guarded
                {
                    public static int ComputeWithIntParam(int x)
                    {
                        int a = x * 5;
                        int b = a + 11;
                        return b ^ 3;
                    }

                    public static string ComputeWithoutIntParam(string text)
                    {
                        var trimmed = text.Trim();
                        var upper = trimmed.ToUpperInvariant();
                        return "[" + upper + "]";
                    }

                    [Obfuscation(Exclude = true)]
                    public static int ExcludedMethod(int x)
                    {
                        int a = x + 10;
                        return a * 2;
                    }

                    public static int TinyMethod() => 42;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AntiDecLiveLib", source);
        var outputPath = Path.Combine(_dir, "AntiDecLiveLib.obf.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Protection =
            {
                AntiDecompiler =
                {
                    Enabled = true,
                    InjectJunkTypes = true,
                    JunkTypeCount = 2,
                    AddSuppressIldasmAttribute = true,
                    AddDecoyAttributes = true
                }
            },
            ControlFlow =
            {
                Enabled = true,
                Mode = ControlFlowMode.Combined,
                Intensity = 100
            },
            Virtualization =
            {
                Enabled = true,
                MaxMethods = 1
            },
            SymbolRenaming = { Enabled = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var bytes = File.ReadAllBytes(outputPath);
        using (var obfModule = ModuleDefMD.Load(bytes))
        {
            var guarded = obfModule.Types.Single(t => t.FullName == "AntiDecompilerLiveFixture.Guarded");
            var vmRun = obfModule.Types.Single(t => t.FullName == "Obfy.Runtime.Vm").FindMethod("Run").ShouldNotBeNull();

            var withInt = guarded.FindMethod("ComputeWithIntParam").ShouldNotBeNull();
            var withoutInt = guarded.FindMethod("ComputeWithoutIntParam").ShouldNotBeNull();
            var excluded = guarded.FindMethod("ExcludedMethod").ShouldNotBeNull();

            bool IsVirtualized(MethodDef m) =>
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == vmRun);

            bool HasAntiDecompilerFilter(MethodDef m) =>
                m.Body.HasExceptionHandlers &&
                m.Body.ExceptionHandlers.Any(eh => eh.HandlerType == ExceptionHandlerType.Filter) &&
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Endfilter) &&
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Switch);

            // Virtualization stayed eligible for its selected method, and the non-VM eligible live method(s) got filter+switch confusion
            // PLUS ControlFlow switch flattening (at least 2 Switch instructions: AntiDecompiler's 2-entry switch + ControlFlow's dispatcher).
            (IsVirtualized(withInt) || IsVirtualized(withoutInt)).ShouldBeTrue();
            if (!IsVirtualized(withInt))
            {
                HasAntiDecompilerFilter(withInt).ShouldBeTrue();
                withInt.Body.Instructions.Count(i => i.OpCode == OpCodes.Switch).ShouldBeGreaterThanOrEqualTo(2);
            }
            if (!IsVirtualized(withoutInt))
            {
                HasAntiDecompilerFilter(withoutInt).ShouldBeTrue();
                withoutInt.Body.Instructions.Count(i => i.OpCode == OpCodes.Switch).ShouldBeGreaterThanOrEqualTo(2);
            }

            HasAntiDecompilerFilter(excluded).ShouldBeFalse();
        }

        LoadAndInvoke(outputPath, "AntiDecompilerLiveFixture.Guarded", "ComputeWithIntParam", 7).ShouldBe(((7 * 5) + 11) ^ 3);
        LoadAndInvoke(outputPath, "AntiDecompilerLiveFixture.Guarded", "ComputeWithoutIntParam", "  obfy ").ShouldBe("[OBFY]");
        LoadAndInvoke(outputPath, "AntiDecompilerLiveFixture.Guarded", "ExcludedMethod", 9).ShouldBe(38);
        LoadAndInvoke(outputPath, "AntiDecompilerLiveFixture.Guarded", "TinyMethod").ShouldBe(42);

        LoadFromStreamAndInvoke(bytes, "AntiDecompilerLiveFixture.Guarded", "ComputeWithIntParam", -4).ShouldBe((((-4) * 5) + 11) ^ 3);
        LoadFromStreamAndInvoke(bytes, "AntiDecompilerLiveFixture.Guarded", "ComputeWithoutIntParam", "test").ShouldBe("[TEST]");

        var decompiled = new CSharpDecompiler(outputPath, new DecompilerSettings()).DecompileWholeModuleAsString();
        (decompiled.Contains("when ", StringComparison.Ordinal) ||
         decompiled.Contains("catch", StringComparison.Ordinal) ||
         decompiled.Contains("goto ", StringComparison.Ordinal))
            .ShouldBeTrue("AntiDecompiler live filter/switch confusion must disrupt clean C# decompilation");
    }

    [Fact]
    public async Task AggressivePreset_AppliesBothAntiDecompilerFilterAndControlFlowSwitchFlattening()
    {
        const string source = """
            namespace AggressiveComboFixture
            {
                public static class Worker
                {
                    public static int LinearMath(int x)
                    {
                        int a = x * 3;
                        int b = a + 7;
                        int c = b ^ 5;
                        return c - 2;
                    }

                    public static int BranchedMath(int x)
                    {
                        int acc = 0;
                        for (int i = 0; i < x; i++)
                        {
                            if (i % 2 == 0)
                                acc += i + 3;
                            else
                                acc += i * 2;
                        }
                        return acc;
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AggressiveComboLib", source);
        var outputPath = Path.Combine(_dir, "AggressiveComboLib.obf.dll");

        var settings = ObfySettings.ForLevel(ObfuscationLevel.Aggressive);
        settings.Level = ObfuscationLevel.Custom;
        settings.ControlFlow.Intensity = 100;
        settings.SymbolRenaming.Enabled = false;
        settings.Protection.MethodEncryption = false;
        settings.Protection.AntiDebug = false;
        settings.Protection.AntiDump = false;
        settings.Protection.AntiTamper.Enabled = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBeGreaterThanOrEqualTo(2);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var worker = obfModule.Types.Single(t => t.FullName == "AggressiveComboFixture.Worker");
            foreach (var name in new[] { "LinearMath", "BranchedMath" })
            {
                var method = worker.FindMethod(name).ShouldNotBeNull();
                method.Body.ExceptionHandlers.Any(eh => eh.HandlerType == ExceptionHandlerType.Filter).ShouldBeTrue(name);
                method.Body.Instructions.Count(i => i.OpCode == OpCodes.Switch).ShouldBeGreaterThanOrEqualTo(2, name);
            }
        }

        LoadAndInvoke(outputPath, "AggressiveComboFixture.Worker", "LinearMath", 10).ShouldBe((((10 * 3) + 7) ^ 5) - 2);
        LoadAndInvoke(outputPath, "AggressiveComboFixture.Worker", "BranchedMath", 6).ShouldBe(3 + 2 + 5 + 6 + 7 + 10);
    }

    [Fact]
    public async Task StaticDispatch_UnresolvedExternalValueTypeAndEnum_AreNotMisclassifiedAsReferenceType()
    {
        var probeModule = new ModuleDefUser("UnresolvedTypeProbe", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        _ = new AssemblyDefUser("UnresolvedTypeProbe", new Version(1, 0, 0, 0)) { Modules = { probeModule } };
        var missingAsm = new AssemblyRefUser("MissingExternalDep", new Version(1, 0, 0, 0));

        var externalEnum = new TypeRefUser(probeModule, "Ext", "MissingEnum", missingAsm);
        var externalStruct = new TypeRefUser(probeModule, "Ext", "MissingStruct", missingAsm);
        var externalClass = new TypeRefUser(probeModule, "Ext", "MissingClass", missingAsm);

        externalEnum.ResolveTypeDef().ShouldBeNull();
        externalStruct.ResolveTypeDef().ShouldBeNull();
        externalClass.ResolveTypeDef().ShouldBeNull();

        VmStaticDispatchRules.TryClassifyTypeDefOrRef(externalEnum, probeModule, out _, out _, out _).ShouldBeFalse();
        VmStaticDispatchRules.TryClassifyTypeDefOrRef(externalStruct, probeModule, out _, out _, out _).ShouldBeFalse();
        VmStaticDispatchRules.TryClassifyTypeDefOrRef(externalClass, probeModule, out _, out _, out _).ShouldBeFalse();

        VmStaticDispatchRules.TryClassifyTypeSig(new ValueTypeSig(externalEnum), probeModule, out _, out _, out _).ShouldBeFalse();
        VmStaticDispatchRules.TryClassifyTypeSig(new ValueTypeSig(externalStruct), probeModule, out _, out _, out _).ShouldBeFalse();
        VmStaticDispatchRules.TryClassifyTypeSig(new ClassSig(externalClass), probeModule, out var classKind, out var classIsVt, out _)
            .ShouldBeTrue();
        classKind.ShouldBe(VmStaticDispatchRules.VmKindRef);
        classIsVt.ShouldBeFalse();

        VmStaticDispatchRules.CanStaticDispatchType(externalEnum, VmOp.Box, probeModule).ShouldBeFalse();
        VmStaticDispatchRules.CanStaticDispatchType(externalEnum, VmOp.UnboxAny, probeModule).ShouldBeFalse();

        var importContext = PipelineContext.ForAssembly(probeModule, new ObfySettings());
        var returnTypeSigs = new TypeSig[] { new ValueTypeSig(externalEnum), new ClassSig(externalClass) };
        var returnTypes = returnTypeSigs.Select(s => s.ToTypeDefOrRef()).ToArray();
        var argumentTypeSigs = new TypeSig[] { new ValueTypeSig(externalStruct), new ClassSig(externalClass) };
        var argumentTypes = argumentTypeSigs.Select(s => s.ToTypeDefOrRef()).ToArray();
        var identity = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var vmType = VmImporter.Import(
            importContext,
            code: [(byte)VmOp.Ret, (byte)VmOp.Ret],
            starts: [0, 1],
            opMap: identity,
            xorKey: new byte[8],
            methods: Array.Empty<IMethod>(),
            fields: Array.Empty<IField>(),
            types: Array.Empty<ITypeDefOrRef>(),
            returnTypes: returnTypes,
            argumentTypes: argumentTypes,
            argumentCounts: [1, 1],
            returnTypeSigs: returnTypeSigs,
            argumentTypeSigs: argumentTypeSigs);

        var metaByteMask = ReadInitStaticByteMask(vmType);
        var retKinds = VmSeed.MaskStaticMetaBytes(vmType.Fields.Single(f => f.Name == "rva_retKinds").InitialValue!, metaByteMask, 0);
        var argKinds = VmSeed.MaskStaticMetaBytes(vmType.Fields.Single(f => f.Name == "rva_argKinds").InitialValue!, metaByteMask, 1);
        retKinds[0].ShouldBe(VmStaticDispatchRules.VmKindUnknown);
        retKinds[1].ShouldBe(VmStaticDispatchRules.VmKindRef);
        argKinds[0].ShouldBe(VmStaticDispatchRules.VmKindUnknown);
        argKinds[1].ShouldBe(VmStaticDispatchRules.VmKindRef);

        // Compile real assembly referencing missing external enum & unbox.any Dep.MissingMode.
        const string depSource = """
            namespace Dep
            {
                public enum MissingMode : byte { Off = 0, On = 7 }
                public class MissingHost { }
            }
            """;
        const string mainSource = """
            namespace MainApp
            {
                public static class Probe
                {
                    public static int UnboxMissingEnum(object o) => (int)(Dep.MissingMode)o;
                    public static Dep.MissingHost EchoMissingClass(Dep.MissingHost h) => h;
                }
            }
            """;

        using var aotModule = VmFixHarness.CompileWithMissingDependency(depSource, mainSource);
        var aotSettings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.NativeAot,
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = false }
        };
        var aotCtx = PipelineContext.ForAssembly(aotModule, aotSettings);
        var aotRes = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(aotCtx);
        aotRes.Success.ShouldBeTrue(aotRes.ErrorMessage);
        aotCtx.SkippedItems.Any(s =>
            s.ItemName.Contains("UnboxMissingEnum", StringComparison.Ordinal) &&
            s.Details == VmSkipReasons.InaccessibleMember)
            .ShouldBeTrue();

        using var defModule = VmFixHarness.CompileWithMissingDependency(depSource, mainSource);
        var defSettings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.Default,
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = false }
        };
        var defCtx = PipelineContext.ForAssembly(defModule, defSettings);
        var defRes = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(defCtx);
        defRes.Success.ShouldBeTrue(defRes.ErrorMessage);

        var defVm = defModule.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
        var defMetaByteMask = ReadInitStaticByteMask(defVm);
        var typeKinds = VmSeed.MaskStaticMetaBytes(defVm.Fields.Single(f => f.Name == "rva_typeKinds").InitialValue!, defMetaByteMask, 6);
        typeKinds.Length.ShouldBe(1);
        (typeKinds[0] & 0x20).ShouldBe(0, "Unresolved external enum must not be marked canBoxUnbox.");
        defVm.Methods.Any(m => m.Name.String.StartsWith("<du_", StringComparison.Ordinal)).ShouldBeFalse();
    }

    private static byte ReadInitStaticByteMask(TypeDef vmType)
    {
        var cctor = vmType.FindStaticConstructor()!;
        var callIdx = cctor.Body.Instructions
            .Select((instr, idx) => (instr, idx))
            .Single(x => x.instr.OpCode == OpCodes.Call && x.instr.Operand is IMethod m && m.Name == "InitStatic")
            .idx;
        return (byte)cctor.Body.Instructions[callIdx - 2].GetLdcI4Value();
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task StaticDispatchVm_InterfaceCallvirtOnly_EmitsOnlyCallvirtAndZeroNonVirtualCall(RuntimeProfile profile)
    {
        const string source = """
            using System;

            namespace DisposableVmFixture
            {
                public sealed class TrackedResource : IDisposable
                {
                    public int DisposeCount;
                    public void Dispose() => DisposeCount++;
                }

                public static class Caller
                {
                    public static int UseDisposable(IDisposable target)
                    {
                        target.Dispose();
                        return 7;
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"DispVm_{profile}", source);
        var outputPath = Path.Combine(_dir, $"DispVm_{profile}.obf.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            Virtualization = { Enabled = true, MaxMethods = 32 },
            SymbolRenaming = { Enabled = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var vmType = obfModule.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var run = vmType.FindMethod("Run").ShouldNotBeNull();
            var useDisp = obfModule.Types.Single(t => t.FullName == "DisposableVmFixture.Caller")
                .FindMethod("UseDisposable").ShouldNotBeNull();
            useDisp.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == run).ShouldBeTrue();

            var disposeHelper = vmType.Methods.Single(m =>
                m.Name.String.StartsWith("<dm_", StringComparison.Ordinal) &&
                m.Body is not null &&
                m.Body.Instructions.Any(i => i.Operand is IMethod target && target.Name == "Dispose"));

            disposeHelper.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Callvirt && i.Operand is IMethod m && m.Name == "Dispose").ShouldBeTrue();
            disposeHelper.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "Dispose").ShouldBeFalse();
        }

        var alc = new AssemblyLoadContext("disp-vm-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var trackedType = asm.GetType("DisposableVmFixture.TrackedResource")!;
            var tracked = Activator.CreateInstance(trackedType)!;
            var caller = asm.GetType("DisposableVmFixture.Caller")!;
            caller.GetMethod("UseDisposable")!.Invoke(null, [tracked]).ShouldBe(7);
            trackedType.GetField("DisposeCount")!.GetValue(tracked).ShouldBe(1);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task StaticDispatchVm_UnresolvedInterfaceCallvirtAndCallFlagRollback_TrackExactDispatchModes()
    {
        // 1. Unresolved external interface callvirt emits ONLY OpCodes.Callvirt and ZERO OpCodes.Call.
        const string depSource = """
            namespace ExtIface
            {
                public interface IPing { int Ping(); }
            }
            """;
        const string mainSource = """
            namespace ExtCaller
            {
                public static class Host
                {
                    public static int CallPing(ExtIface.IPing target) => target.Ping();
                }
            }
            """;

        using var module = VmFixHarness.CompileWithMissingDependency(depSource, mainSource);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.NativeAot,
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = false }
        };
        var ctx = PipelineContext.ForAssembly(module, settings);
        var res = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance).ObfuscateAsync(ctx);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
        var pingHelper = vmType.Methods.Single(m =>
            m.Name.String.StartsWith("<dm_", StringComparison.Ordinal) &&
            m.Body is not null &&
            m.Body.Instructions.Any(i => i.Operand is IMethod target && target.Name == "Ping"));
        pingHelper.Body.Instructions.Any(i => i.OpCode == OpCodes.Callvirt && i.Operand is IMethod m && m.Name == "Ping").ShouldBeTrue();
        pingHelper.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "Ping").ShouldBeFalse();

        // 2. Rollback restores MethodCallFlags even when a failing method adds Callvirt to an already-Call method,
        //    and EmitInvokeHelper branches on isVirt ONLY when BOTH Call and Callvirt flags are present.
        var tableModule = new ModuleDefUser("CallFlagProbe", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        _ = new AssemblyDefUser("CallFlagProbe", new Version(1, 0, 0, 0)) { Modules = { tableModule } };
        var boxType = new TypeDefUser("Demo", "Worker", tableModule.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = dnlib.DotNet.TypeAttributes.Public | dnlib.DotNet.TypeAttributes.BeforeFieldInit
        };
        tableModule.Types.Add(boxType);

        var nonVirtualInst = new MethodDefUser("Step", MethodSig.CreateInstance(tableModule.CorLibTypes.Int32),
            dnlib.DotNet.MethodImplAttributes.IL, dnlib.DotNet.MethodAttributes.Public)
        {
            Body = new CilBody()
        };
        nonVirtualInst.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        nonVirtualInst.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var goodCaller = new MethodDefUser("GoodCall", MethodSig.CreateStatic(tableModule.CorLibTypes.Int32, new ClassSig(boxType)),
            dnlib.DotNet.MethodImplAttributes.IL, dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        goodCaller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        goodCaller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, nonVirtualInst));
        goodCaller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var badCaller = new MethodDefUser("BadCallvirt", MethodSig.CreateStatic(tableModule.CorLibTypes.Int32, new ClassSig(boxType)),
            dnlib.DotNet.MethodImplAttributes.IL, dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        badCaller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        badCaller.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, nonVirtualInst));
        badCaller.Body.Instructions.Add(Instruction.Create(OpCodes.Volatile)); // forces TryEncode rollback
        badCaller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        boxType.Methods.Add(nonVirtualInst);
        boxType.Methods.Add(goodCaller);
        boxType.Methods.Add(badCaller);

        var tables = new VmMemberTables();
        var emptyIds = new Dictionary<MethodDef, int>();
        VmEncoder.TryEncode(goodCaller, emptyIds, tables, out var goodCode, out _).ShouldBeTrue();
        tables.MethodCallFlags.ShouldBe([VmMemberTables.CallFlag]);

        VmEncoder.TryEncode(badCaller, emptyIds, tables, out _, out var badSkip).ShouldBeFalse();
        badSkip.ShouldBe(VmSkipReasons.UnsupportedOpcode);
        tables.MethodCallFlags.ShouldBe([VmMemberTables.CallFlag]);

        // Call-only -> only OpCodes.Call; Call|Callvirt -> branches on ldarg.2 (isVirt) with both Call and Callvirt.
        var identity = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var callOnlyVm = VmImporter.Import(
            PipelineContext.ForAssembly(tableModule, new ObfySettings()),
            goodCode, [0], identity, new byte[8],
            tables.Methods, tables.Fields, tables.Types,
            [tableModule.CorLibTypes.Int32.ToTypeDefOrRef()],
            [new ClassSig(boxType).ToTypeDefOrRef()], [1],
            methodCallFlags: tables.MethodCallFlags);
        var callOnlyHelper = callOnlyVm.Methods.Single(m => m.Name == "<dm_0>");
        callOnlyHelper.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == nonVirtualInst).ShouldBeTrue();
        callOnlyHelper.Body.Instructions.Any(i => i.OpCode == OpCodes.Callvirt).ShouldBeFalse();

        // Remove the Volatile instruction and encode both Call and Callvirt for the same method.
        badCaller.Body.Instructions.RemoveAt(2);
        VmEncoder.TryEncode(badCaller, emptyIds, tables, out _, out _).ShouldBeTrue();
        tables.MethodCallFlags.ShouldBe([(byte)(VmMemberTables.CallFlag | VmMemberTables.CallvirtFlag)]);

        var bothVm = VmImporter.Import(
            PipelineContext.ForAssembly(tableModule, new ObfySettings()),
            goodCode, [0], identity, new byte[8],
            tables.Methods, tables.Fields, tables.Types,
            [tableModule.CorLibTypes.Int32.ToTypeDefOrRef()],
            [new ClassSig(boxType).ToTypeDefOrRef()], [1],
            methodCallFlags: tables.MethodCallFlags);
        var bothHelper = bothVm.Methods.Single(m => m.Name == "<dm_0>");
        bothHelper.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == nonVirtualInst).ShouldBeTrue();
        bothHelper.Body.Instructions.Any(i => i.OpCode == OpCodes.Callvirt && i.Operand == nonVirtualInst).ShouldBeTrue();
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task StaticDispatchVm_BoxFloatAsDoubleAndDoubleAsFloat_ProducesExactBitRepresentations(RuntimeProfile profile)
    {
        const string source = """
            namespace FloatBoxFixture
            {
                public static class Probe
                {
                    public static object BoxFloatAsDouble(float f) => null!;
                    public static object BoxDoubleAsFloat(double d) => null!;
                    public static object BoxWidenedSumAsFloat(float f, double d) => null!;
                }
            }
            """;

        var module = ModuleDefMD.Load(File.ReadAllBytes(CoreServicesTestSupport.CompileLibrary(_dir, $"FBoxIn_{profile}", source)));
        var probe = module.Types.Single(t => t.FullName == "FloatBoxFixture.Probe");
        var singleRef = module.CorLibTypes.Single.ToTypeDefOrRef();
        var doubleRef = module.CorLibTypes.Double.ToTypeDefOrRef();

        var m1 = probe.FindMethod("BoxFloatAsDouble")!;
        m1.Body = new CilBody();
        m1.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        m1.Body.Instructions.Add(Instruction.Create(OpCodes.Box, doubleRef));
        m1.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var m2 = probe.FindMethod("BoxDoubleAsFloat")!;
        m2.Body = new CilBody();
        m2.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        m2.Body.Instructions.Add(Instruction.Create(OpCodes.Box, singleRef));
        m2.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var m3 = probe.FindMethod("BoxWidenedSumAsFloat")!;
        m3.Body = new CilBody();
        m3.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        m3.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        m3.Body.Instructions.Add(Instruction.Create(OpCodes.Add));
        m3.Body.Instructions.Add(Instruction.Create(OpCodes.Box, singleRef));
        m3.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = false }
        };
        var ctx = PipelineContext.ForAssembly(module, settings);
        var res = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance).ObfuscateAsync(ctx);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
        var run = vmType.FindMethod("Run").ShouldNotBeNull();
        m1.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == run).ShouldBeTrue();
        m2.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == run).ShouldBeTrue();
        m3.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == run).ShouldBeTrue();

        var outPath = Path.Combine(_dir, $"FBoxOut_{profile}.obf.dll");
        module.Write(outPath);

        var r1 = LoadAndInvoke(outPath, "FloatBoxFixture.Probe", "BoxFloatAsDouble", 1.5f);
        r1.ShouldBeOfType<double>();
        BitConverter.DoubleToInt64Bits((double)r1!).ShouldBe(BitConverter.DoubleToInt64Bits(1.5f));

        var r1Neg = LoadAndInvoke(outPath, "FloatBoxFixture.Probe", "BoxFloatAsDouble", -12.375f);
        r1Neg.ShouldBeOfType<double>();
        BitConverter.DoubleToInt64Bits((double)r1Neg!).ShouldBe(BitConverter.DoubleToInt64Bits(-12.375f));

        var r2 = LoadAndInvoke(outPath, "FloatBoxFixture.Probe", "BoxDoubleAsFloat", 3.25);
        r2.ShouldBeOfType<float>();
        BitConverter.SingleToInt32Bits((float)r2!).ShouldBe(BitConverter.SingleToInt32Bits((float)3.25));

        var r3 = LoadAndInvoke(outPath, "FloatBoxFixture.Probe", "BoxWidenedSumAsFloat", 1.25f, 2.5);
        r3.ShouldBeOfType<float>();
        BitConverter.SingleToInt32Bits((float)r3!).ShouldBe(BitConverter.SingleToInt32Bits((float)(1.25f + 2.5)));
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task StaticDispatchVm_LdelemOnByteAndUShortArrays_ZeroExtendsWithoutCovarianceCorruption(RuntimeProfile profile)
    {
        const string source = """
            namespace LdelemArrayFixture
            {
                public static class Probe
                {
                    public static int ReadByte(byte[] arr, int index) => 0;
                    public static int ReadSByte(sbyte[] arr, int index) => 0;
                    public static int ReadUShort(ushort[] arr, int index) => 0;
                    public static int ReadShort(short[] arr, int index) => 0;
                }
            }
            """;

        var module = ModuleDefMD.Load(File.ReadAllBytes(CoreServicesTestSupport.CompileLibrary(_dir, $"LdelemIn_{profile}", source)));
        var probe = module.Types.Single(t => t.FullName == "LdelemArrayFixture.Probe");
        foreach (var name in new[] { "ReadByte", "ReadSByte", "ReadUShort", "ReadShort" })
        {
            var method = probe.FindMethod(name)!;
            method.Body = new CilBody();
            method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I4));
            method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = false }
        };
        var ctx = PipelineContext.ForAssembly(module, settings);
        var res = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance).ObfuscateAsync(ctx);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
        var run = vmType.FindMethod("Run").ShouldNotBeNull();
        foreach (var name in new[] { "ReadByte", "ReadSByte", "ReadUShort", "ReadShort" })
            probe.FindMethod(name)!.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == run).ShouldBeTrue();

        if (profile != RuntimeProfile.Default)
            AssertVmTypeHasNoDynamicReflectionCalls(vmType);

        var outPath = Path.Combine(_dir, $"LdelemOut_{profile}.obf.dll");
        module.Write(outPath);

        LoadAndInvoke(outPath, "LdelemArrayFixture.Probe", "ReadByte", new byte[] { 0xFF }, 0).ShouldBe(255);
        LoadAndInvoke(outPath, "LdelemArrayFixture.Probe", "ReadSByte", new sbyte[] { -1 }, 0).ShouldBe(-1);
        LoadAndInvoke(outPath, "LdelemArrayFixture.Probe", "ReadUShort", new ushort[] { 0xFFFF }, 0).ShouldBe(65535);
        LoadAndInvoke(outPath, "LdelemArrayFixture.Probe", "ReadShort", new short[] { -1 }, 0).ShouldBe(-1);
    }

    [Fact]
    public async Task AntiDecompiler_NestedTypeGetsLiveConfusion_AndOpaquePredicatesSkipLeadingEhPreamble()
    {
        const string source = """
            namespace NestedConfusionFixture
            {
                public static class Outer
                {
                    public static class Nested
                    {
                        public static int Transform(int x)
                        {
                            int a = x * 4;
                            int b = a + 9;
                            int c = b ^ 7;
                            return c - 1;
                        }
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "NestedConfLib", source);
        var outputPath = Path.Combine(_dir, "NestedConfLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDecompiler.Enabled = true;
        settings.Protection.AntiDecompiler.InjectJunkTypes = false;
        settings.Protection.AntiDecompiler.AddSuppressIldasmAttribute = false;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.OpaquePredicate;
        settings.ControlFlow.Intensity = 100;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var outer = obfModule.Types.Single(t => t.FullName == "NestedConfusionFixture.Outer");
            var nested = outer.NestedTypes.Single(t => t.Name == "Nested");
            var transform = nested.FindMethod("Transform").ShouldNotBeNull();

            transform.Body.HasExceptionHandlers.ShouldBeTrue();
            transform.Body.ExceptionHandlers.Any(eh => eh.HandlerType == ExceptionHandlerType.Filter).ShouldBeTrue();
            ControlFlowFlattener.TryGetLeadingEhPreambleEnd(transform, out var preambleEnd).ShouldBeTrue();
            preambleEnd.ShouldBeGreaterThan(0);

            // Verify no InvalidProgramException opaque-predicate trap was injected inside the AntiDecompiler EH preamble.
            for (var i = 0; i < preambleEnd; i++)
            {
                var instr = transform.Body.Instructions[i];
                if (instr.OpCode == OpCodes.Newobj && instr.Operand is IMethod ctor)
                    ctor.DeclaringType?.FullName.ShouldNotBe("System.InvalidProgramException");
            }
        }

        LoadAndInvoke(outputPath, "NestedConfusionFixture.Outer+Nested", "Transform", 5).ShouldBe((((5 * 4) + 9) ^ 7) - 1);
    }

    private static void AssertStaticDispatchFixtureRuntime(string assemblyPath)
    {
        var alc = new AssemblyLoadContext("static-vm-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(assemblyPath);
            var exercise = asm.GetType("Wave3Fixtures.VmExercise").ShouldNotBeNull();
            var dogType = asm.GetType("Wave3Fixtures.DerivedDog").ShouldNotBeNull();
            var enumType = asm.GetType("Wave3Fixtures.SampleByteEnum").ShouldNotBeNull();

            exercise.GetMethod("CallStaticAndMath")!.Invoke(null, [4, 5]).ShouldBe(((4 * 2 + 5) * 2 + 3) - 4);
            exercise.GetMethod("DispatchVirtualAndDirect")!.Invoke(null, [7]).ShouldBe("DOG:Rex:13|s=17|k=5");

            var betaEnum = Enum.ToObject(enumType, (byte)9);
            var dogInstance = Activator.CreateInstance(dogType, ["Bolt", betaEnum, 11])!;
            exercise.GetMethod("ArrayAndCastOps")!.Invoke(null, [3, dogInstance]).ShouldBe("ok:Bolt:19");
            exercise.GetMethod("ArrayAndCastOps")!.Invoke(null, [2, "not-a-dog"]).ShouldBe("not-dog:19");
            exercise.GetMethod("CastStrict")!.Invoke(null, [dogInstance]).ShouldBe("Bolt");
            exercise.GetMethod("CastStrict")!.Invoke(null, [null]).ShouldBe("<null>");

            var castTie = Should.Throw<TargetInvocationException>(() =>
                exercise.GetMethod("CastStrict")!.Invoke(null, ["bad-cast"]));
            castTie.InnerException.ShouldBeOfType<InvalidCastException>();

            var alphaEnum = Enum.ToObject(enumType, (byte)5);
            exercise.GetMethod("BoxUnboxAndGenericList")!.Invoke(null, [14, alphaEnum]).ShouldBe("2:17:5");
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void AssertHasSwitch(TypeDef vmType, string methodName)
    {
        var method = vmType.FindMethod(methodName).ShouldNotBeNull();
        method.Body.ShouldNotBeNull();
        method.Body.Instructions.Any(i => i.OpCode == OpCodes.Switch)
            .ShouldBeTrue($"{methodName} should contain a static switch dispatcher.");
    }

    private static void AssertVmTypeHasNoDynamicReflectionCalls(TypeDef vmType)
    {
        var forbidden = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Reflection.MethodBase::Invoke",
            "System.Reflection.ConstructorInfo::Invoke",
            "System.Reflection.MethodBase::GetParameters",
            "System.Reflection.MethodBase::GetMethodFromHandle",
            "System.Reflection.FieldInfo::GetFieldFromHandle",
            "System.Type::GetTypeFromHandle",
            "System.Reflection.FieldInfo::GetValue",
            "System.Reflection.FieldInfo::SetValue",
            "System.Array::CreateInstance",
            "System.Array::GetValue",
            "System.Array::SetValue",
            "System.Type::IsInstanceOfType",
            "System.Type::GetTypeCode",
            "System.Type::GetElementType",
            "System.Enum::GetUnderlyingType",
            "System.Enum::ToObject",
            "System.Convert::ChangeType"
        };

        var violations = new List<string>();
        foreach (var type in SelfAndNested(vmType))
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body is null)
                    continue;

                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.Operand is not IMethod target)
                        continue;

                    var declName = target.DeclaringType?.FullName;
                    if (string.IsNullOrEmpty(declName))
                        continue;

                    var key = declName + "::" + target.Name;
                    if (forbidden.Contains(key))
                        violations.Add($"{method.FullName} calls {key}");
                }
            }
        }

        violations.ShouldBeEmpty();

        static IEnumerable<TypeDef> SelfAndNested(TypeDef root)
        {
            yield return root;
            foreach (var nested in root.NestedTypes)
            {
                foreach (var child in SelfAndNested(nested))
                    yield return child;
            }
        }
    }

    private static object? LoadAndInvoke(string assemblyPath, string typeName, string methodName, params object?[] args)
    {
        var alc = new AssemblyLoadContext("w3-disk-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(assemblyPath);
            return asm.GetType(typeName)!.GetMethod(methodName)!.Invoke(null, args);
        }
        finally
        {
            alc.Unload();
        }
    }

    private static object? LoadFromStreamAndInvoke(byte[] peBytes, string typeName, string methodName, params object?[] args)
    {
        var alc = new AssemblyLoadContext("w3-stream-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            using var ms = new MemoryStream(peBytes);
            var asm = alc.LoadFromStream(ms);
            return asm.GetType(typeName)!.GetMethod(methodName)!.Invoke(null, args);
        }
        finally
        {
            alc.Unload();
        }
    }

    private static int GetMethodIlStartFileOffset(ModuleDefMD module, byte[] peBytes, MethodDef method)
    {
        var rvaOffset = (int)module.Metadata.PEImage.ToFileOffset(method.RVA);
        var flags = peBytes[rvaOffset];
        var headerBytes = (flags & 0x03) == 0x03 ? ((peBytes[rvaOffset + 1] >> 4) * 4) : 1;
        return rvaOffset + headerBytes;
    }
}
