using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Obfy.Core.Virtualization;
using Shouldly;

namespace Obfy.Tests.Virtualization;

public class VmPolicyAndHardeningTests
{
    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task VirtualizationObfuscator_IsEnabled_IsTrueOnRestrictedProfiles_AndSkipsLiteralEncryptionForSelectedMethods(
        RuntimeProfile profile)
    {
        var logger = new Mock<ILogger<VirtualizationObfuscator>>();
        var vmObfuscator = new VirtualizationObfuscator(logger.Object);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ConstantEncryption = { Enabled = true },
            Virtualization = { Enabled = true }
        };

        vmObfuscator.IsEnabled(settings).ShouldBeTrue();

        const string source = """
            public static class Lib
            {
                public static string Secret() => "profile-secret";
                public static int Number() => 123456;
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, settings);
        var pipeline = new ObfuscationPipeline(
            new IObfuscator[]
            {
                new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance),
                new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance),
                vmObfuscator
            },
            NullLogger<ObfuscationPipeline>.Instance);

        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var vmType = module.Types.Single(t => t.Namespace == "Obfy.Runtime" && t.Name == "Vm");
        var run = vmType.FindMethod("Run")!;
        var lib = module.Types.Single(t => t.Name == "Lib");
        lib.FindMethod("Secret")!.Body.Instructions.ShouldContain(
            i => i.OpCode == OpCodes.Call && i.Operand == run);
        lib.FindMethod("Number")!.Body.Instructions.ShouldContain(
            i => i.OpCode == OpCodes.Call && i.Operand == run);

        VmExecuteHarness.Invoke(module, asm =>
        {
            var t = asm.GetType("Lib")!;
            return ((string)t.GetMethod("Secret")!.Invoke(null, null)!, (int)t.GetMethod("Number")!.Invoke(null, null)!);
        }).ShouldBe(("profile-secret", 123456));
    }

    [Fact]
    public async Task Vm_IsImportedAsNotPublic_AndRenamedEvenWhenPreservePublicApiIsTrue()
    {
        const string source = """
            public static class PublicApi
            {
                public static int Add(int a, int b) => a + b;
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Virtualization = { Enabled = true },
            SymbolRenaming = { Enabled = true, PreservePublicApi = true }
        });

        var vmResult = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        vmResult.Success.ShouldBeTrue(vmResult.ErrorMessage);

        var importedVm = module.Types.Single(t => t.Namespace == "Obfy.Runtime" && t.Name == "Vm");
        importedVm.IsNotPublic.ShouldBeTrue();
        importedVm.IsPublic.ShouldBeFalse();
        var importedRun = importedVm.FindMethod("Run")!;
        importedRun.IsAssembly.ShouldBeTrue();
        importedRun.IsPublic.ShouldBeFalse();

        // Imported VM must not reference VmOp or Obfy.VmRuntime assembly.
        module.GetAssemblyRefs().ShouldNotContain(r => r.Name == "Obfy.VmRuntime");
        module.GetTypeRefs().ShouldNotContain(t => t.Name == "VmOp");

        var renameResult = await new SymbolRenamingObfuscator(
                new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context);
        renameResult.Success.ShouldBeTrue(renameResult.ErrorMessage);

        module.Types.ShouldNotContain(t => t.Name == "Vm");
        importedVm.FindMethod("Run").ShouldBeNull("Run should be renamed even when PreservePublicApi = true");

        VmExecuteHarness.Invoke(module, assembly =>
        {
            assembly.GetExportedTypes().Select(t => t.FullName).ShouldBe(new[] { "PublicApi" });
            return assembly.GetType("PublicApi")!.GetMethod("Add")!.Invoke(null, new object[] { 19, 23 });
        }).ShouldBe(42);
    }

    [Fact]
    public async Task VmRun_IsNotFlattenedByControlFlowObfuscator()
    {
        const string source = """
            public static class Lib
            {
                public static int Compute(int a, int b)
                {
                    var x = a + b;
                    var y = x * 3;
                    if (y > 10)
                        return y - 1;
                    return y + 1;
                }
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Virtualization = { Enabled = true },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        });

        (await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var vmType = module.Types.Single(t => t.Name == "Vm");
        var run = vmType.FindMethod("Run")!;
        var opcodesBefore = run.Body.Instructions.Select(i => i.OpCode).ToArray();

        (await new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        run.Body.Instructions.Select(i => i.OpCode).ToArray().ShouldBe(opcodesBefore);
    }

    [Fact]
    public async Task RuntimeInjection_IsSingleAuthority_ForMethodEncryptionAndControlFlowAndAntiDecompiler()
    {
        var module = new ModuleDefUser("PolicyTest", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser("PolicyTest", new Version(1, 0, 0, 0)).Modules.Add(module);

        // 1. Registered Obfy.Runtime helper with EncryptIl = true must NOT be blocked by AllowType.
        var encryptHelper = new TypeDefUser("Obfy.Runtime", "<Encryptable>", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };
        module.Types.Add(encryptHelper);
        var encryptMethod = AddIntMethod(encryptHelper, "Run");

        // 2. Registered helper outside Obfy.Runtime must flatten under ControlFlow even when Inclusions exclude it.
        var customHelper = new TypeDefUser("App.Internal", "Helper", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };
        module.Types.Add(customHelper);
        var customMethod = AddIntMethod(customHelper, "Transform");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Inclusions = { Namespaces = ["OnlyThisNs"] },
            Protection =
            {
                MethodEncryption = true,
                AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 2, JunkMethodsPerType = 1, AddDecoyAttributes = true }
            },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 },
            SymbolRenaming = { Enabled = true, Mode = NamingMode.Sequential, PreservePublicApi = false }
        };
        var context = PipelineContext.ForAssembly(module, settings);
        RuntimeInjection.Register(context, encryptHelper, new RuntimeHelperOptions { EncryptIl = true, FlattenControlFlow = false, Rename = true });
        RuntimeInjection.Register(context, customHelper, RuntimeHelperOptions.Default);

        (await new AntiDecompilerObfuscator(NullLogger<AntiDecompilerObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var junkTypes = module.Types
            .Where(t => !t.IsGlobalModuleType && t != encryptHelper && t != customHelper &&
                        t.Name != AntiDecompilerObfuscator.ConfusedByAttributeName &&
                        t.Name != AntiDecompilerObfuscator.DotfuscatorAttributeName)
            .ToList();
        junkTypes.Count.ShouldBe(2);
        var originalJunkNames = junkTypes.Select(t => (Ns: t.Namespace.String, Name: t.Name.String)).ToList();

        foreach (var junk in junkTypes)
            context.InjectedHelpers[junk].ShouldBe(RuntimeHelperOptions.Pinned);
        var confusedBy = module.Types.Single(t => t.Name == AntiDecompilerObfuscator.ConfusedByAttributeName);
        var dotfuscator = module.Types.Single(t => t.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName);
        context.InjectedHelpers[confusedBy].ShouldBe(RuntimeHelperOptions.Pinned);
        context.InjectedHelpers[dotfuscator].ShouldBe(RuntimeHelperOptions.Pinned);

        (await new MethodEncryptionObfuscator(NullLogger<MethodEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        var encryptedMethods = context.MethodEncryptionMetadata!.Entries.Select(e => e.Method).ToHashSet();
        encryptedMethods.ShouldContain(encryptMethod);
        foreach (var junk in junkTypes)
        {
            foreach (var jm in junk.Methods)
                encryptedMethods.ShouldNotContain(jm);
        }

        var beforeCustomCount = customMethod.Body.Instructions.Count;
        (await new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        customMethod.Body.Instructions.Count.ShouldBeGreaterThan(beforeCustomCount);

        (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        // Junk type names/namespaces stay pinned (zero-width confusing names are not overwritten with a, b, c).
        junkTypes.Select(t => (Ns: t.Namespace.String, Name: t.Name.String)).ToList().ShouldBe(originalJunkNames);
    }

    [Fact]
    public void Vm_BoxReturnAndToClr_FaultOnObjectOrFloatForIntegralBoolChar()
    {
        const string source = """
            public static class Helpers
            {
                public static int TakeInt(int x) => x;
                public static bool TakeBool(bool b) => b;
                public static char TakeChar(char c) => c;
            }
            public static class Lib
            {
                public static int RetObjAsInt() => 0;
                public static int RetFloatAsInt() => 0;
                public static bool RetObjAsBool() => false;
                public static char RetFloatAsChar() => 'a';
                public static int CallObjIntoInt() => 0;
                public static bool CallFloatIntoBool() => false;
                public static char CallObjIntoChar() => 'a';
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var helpers = module.Types.Single(t => t.Name == "Helpers");
        var takeInt = helpers.FindMethod("TakeInt")!;
        var takeBool = helpers.FindMethod("TakeBool")!;
        var takeChar = helpers.FindMethod("TakeChar")!;

        ReplaceBody(module, "Lib", "RetObjAsInt", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "not-an-int"));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });
        ReplaceBody(module, "Lib", "RetFloatAsInt", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Ldc_R4, 1.5f));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });
        ReplaceBody(module, "Lib", "RetObjAsBool", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });
        ReplaceBody(module, "Lib", "RetFloatAsChar", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Ldc_R4, 65.0f));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });
        ReplaceBody(module, "Lib", "CallObjIntoInt", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "bad"));
            b.Instructions.Add(Instruction.Create(OpCodes.Call, takeInt));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });
        ReplaceBody(module, "Lib", "CallFloatIntoBool", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Ldc_R4, 1.0f));
            b.Instructions.Add(Instruction.Create(OpCodes.Call, takeBool));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });
        ReplaceBody(module, "Lib", "CallObjIntoChar", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            b.Instructions.Add(Instruction.Create(OpCodes.Call, takeChar));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });

        var methods = new[]
        {
            "RetObjAsInt", "RetFloatAsInt", "RetObjAsBool", "RetFloatAsChar",
            "CallObjIntoInt", "CallFloatIntoBool", "CallObjIntoChar"
        };

        VmFixHarness.VirtualizeAndRun(module, "Lib", methods, assembly =>
        {
            var lib = VmExecuteHarness.GetType(assembly, "Lib");
            foreach (var name in methods)
            {
                var ex = Should.Throw<System.Reflection.TargetInvocationException>(() => lib.GetMethod(name)!.Invoke(null, null));
                var inner = ex.InnerException.ShouldBeOfType<InvalidOperationException>($"{name} must fault");
                inner.Message.ShouldNotContain("type mismatch", Case.Insensitive, name);
                inner.Message.ShouldNotContain("Obfy", Case.Insensitive, name);
            }
            return null;
        });
    }

    [Fact]
    public void Vm_DoThrow_PreservesOriginalStackTrace_AndInvokePreservesTargetExceptionWhenTargetNonNull()
    {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;

            public class Left { public int Value() => 1; }
            public class Right { }

            public static class Helpers
            {
                [MethodImpl(MethodImplOptions.NoInlining)]
                public static void OriginThrowSite() => throw new InvalidOperationException("orig");

                public static Exception CaptureThrown()
                {
                    try
                    {
                        OriginThrowSite();
                        return null!;
                    }
                    catch (Exception ex)
                    {
                        return ex;
                    }
                }
            }

            public static class Lib
            {
                public static void Rethrow(Exception ex) => throw ex;
                public static int MismatchedTarget() => 0;
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var leftValue = module.Types.Single(t => t.Name == "Left").FindMethod("Value")!;
        var rightCtor = module.Types.Single(t => t.Name == "Right").FindMethod(".ctor")!;
        ReplaceBody(module, "Lib", "MismatchedTarget", b =>
        {
            b.Instructions.Add(Instruction.Create(OpCodes.Newobj, rightCtor));
            b.Instructions.Add(Instruction.Create(OpCodes.Call, leftValue));
            b.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });

        VmFixHarness.VirtualizeAndRun(module, "Lib", new[] { "Rethrow", "MismatchedTarget" }, assembly =>
        {
            var capture = VmExecuteHarness.GetType(assembly, "Helpers").GetMethod("CaptureThrown")!;
            var captured = (Exception)capture.Invoke(null, null)!;
            var rethrow = VmExecuteHarness.GetType(assembly, "Lib").GetMethod("Rethrow")!;

            var ex = Should.Throw<System.Reflection.TargetInvocationException>(() => rethrow.Invoke(null, new object[] { captured }));
            var inner = ex.InnerException.ShouldBeOfType<InvalidOperationException>();
            inner.StackTrace.ShouldNotBeNull();
            inner.StackTrace!.ShouldContain("OriginThrowSite");

            var mismatched = VmExecuteHarness.GetType(assembly, "Lib").GetMethod("MismatchedTarget")!;
            var targetEx = Should.Throw<System.Reflection.TargetInvocationException>(() => mismatched.Invoke(null, null));
            targetEx.InnerException.ShouldBeOfType<System.Reflection.TargetException>();
            return null;
        });
    }

    [Fact]
    public void VmEncoder_Rejects256ParameterMethod_WhileAllowing255Parameters()
    {
        var module = new ModuleDefUser("ParamLimit", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser("ParamLimit", new Version(1, 0, 0, 0)).Modules.Add(module);
        var type = new TypeDefUser("N", "Lib", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        MethodDef AddNParamMethod(string name, int paramCount)
        {
            var paramTypes = Enumerable.Repeat(module.CorLibTypes.Int32, paramCount).ToArray();
            var m = new MethodDefUser(
                name,
                MethodSig.CreateStatic(module.CorLibTypes.Int32, paramTypes),
                MethodImplAttributes.IL,
                MethodAttributes.Public | MethodAttributes.Static);
            m.Body = new CilBody();
            m.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            m.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            type.Methods.Add(m);
            return m;
        }

        var m256 = AddNParamMethod("M256", 256);
        var m255 = AddNParamMethod("M255", 255);

        VmEncoder.TryEncode(m256, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var reason256)
            .ShouldBeFalse();
        reason256.ShouldBe(VmSkipReasons.IndexOutOfRange);

        VmEncoder.TryEncode(m255, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var reason255)
            .ShouldBeTrue(reason255);

        var selected = VmEncoder.Select(new[] { m256, m255 }, maxMethods: 10);
        selected.ShouldContain(m255);
        selected.ShouldNotContain(m256);
    }

    [Fact]
    public async Task SelectSet_IsCachedOnPipelineContext_WithNoDuplicateWarnings()
    {
        const string source = """
            using System.Reflection;

            [Obfuscation(Feature = "unknown-custom-feature", Exclude = false)]
            public static class Lib
            {
                public static string Greet() => "hello-cached";
                public static int Magic() => 777777;
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ConstantEncryption = { Enabled = true },
            Virtualization = { Enabled = true }
        });

        var firstSet = VirtualizationObfuscator.SelectSet(context);
        var cachedPlan = context.VmSelectionPlan;
        cachedPlan.ShouldNotBeNull();
        var secondSet = VirtualizationObfuscator.SelectSet(context);
        ReferenceEquals(context.VmSelectionPlan, cachedPlan).ShouldBeTrue();
        secondSet.ShouldBe(firstSet);

        var pipeline = new ObfuscationPipeline(
            new IObfuscator[]
            {
                new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance),
                new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance),
                new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            },
            NullLogger<ObfuscationPipeline>.Instance);

        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        ReferenceEquals(context.VmSelectionPlan, cachedPlan).ShouldBeTrue();

        var featureWarnings = context.Warnings
            .Where(w => w.Contains("unknown-custom-feature", StringComparison.Ordinal))
            .ToList();
        featureWarnings.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Pipeline_BorderlineMethodMutatedByAntiDebug_IsEncryptedInsteadOfDroppedWithPlaintext()
    {
        var (module, borderline) = CreateBorderlineMethodModule(
            "Borderline", "Lib", "Borderline", "Sec45", callCount: 21_839);

        // Sanity check: without AntiDebug reserve, borderline encodes cleanly at offset 65533 <= 65535.
        VmEncoder.TryEncode(borderline, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var sanityReason)
            .ShouldBeTrue(sanityReason);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ConstantEncryption = { Enabled = true },
            Protection = { AntiDebug = true },
            Virtualization = { Enabled = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);
        var pipeline = new ObfuscationPipeline(
            new IObfuscator[]
            {
                new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance),
                new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance),
                new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance),
                new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            },
            NullLogger<ObfuscationPipeline>.Instance);

        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Borderline was excluded conservatively by SelectSet, so it was encrypted rather than left plaintext!
        borderline.Body.Instructions.ShouldNotContain(
            i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "Sec45"));
        borderline.Body.Instructions.ShouldNotContain(
            i => i.OpCode == OpCodes.Ldc_I4 && Equals(i.Operand, 987654321));
        context.SkippedItems.ShouldContain(s =>
            s.ItemName.Contains("Borderline", StringComparison.Ordinal) &&
            s.Details == VmSkipReasons.IndexOutOfRange);
    }

    [Fact]
    public async Task Pipeline_BorderlineEntryPointMutatedByAntiTamper_IsEncryptedInsteadOfDroppedWithPlaintext()
    {
        var (module, main) = CreateBorderlineMethodModule(
            "BorderlineEntry", "Program", "Main", "Ent45", callCount: 21_839);
        module.EntryPoint = main;

        // Sanity check: without AntiTamper reserve, Main fits at 65,533 <= 65,535.
        VmEncoder.TryEncode(main, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var sanityReason)
            .ShouldBeTrue(sanityReason);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ConstantEncryption = { Enabled = true },
            Protection = { AntiTamper = { Enabled = true, CheckEntryPoint = true, CheckModuleInitializer = false } },
            Virtualization = { Enabled = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);
        var pipeline = new ObfuscationPipeline(
            new IObfuscator[]
            {
                new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance),
                new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance),
                new AntiTamperObfuscator(NullLogger<AntiTamperObfuscator>.Instance),
                new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            },
            NullLogger<ObfuscationPipeline>.Instance);

        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        main.Body.Instructions.ShouldNotContain(
            i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "Ent45"));
        main.Body.Instructions.ShouldNotContain(
            i => i.OpCode == OpCodes.Ldc_I4 && Equals(i.Operand, 987654321));
        context.SkippedItems.ShouldContain(s =>
            s.ItemName.Contains("Main", StringComparison.Ordinal) &&
            s.Details == VmSkipReasons.IndexOutOfRange);
    }

    private static (ModuleDefUser Module, MethodDef Method) CreateBorderlineMethodModule(
        string assemblyName,
        string typeName,
        string methodName,
        string secret,
        int callCount)
    {
        var module = new ModuleDefUser(assemblyName, Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser(assemblyName, new Version(1, 0, 0, 0)).Modules.Add(module);
        var type = new TypeDefUser("N", typeName, module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        var helper = new MethodDefUser(
            "Ping",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        helper.Body = new CilBody();
        helper.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(helper);

        var method = new MethodDefUser(
            methodName,
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        var end = Instruction.Create(OpCodes.Ldc_I4_1);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, end));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, secret));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 987654321));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        for (var i = 0; i < callCount; i++)
            method.Body.Instructions.Add(Instruction.Create(OpCodes.Call, helper));
        method.Body.Instructions.Add(end);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);
        return (module, method);
    }

    [Fact]
    public async Task MidPipelineMutation_DroppingMethodFromEncodeFinal_StillEncryptsSkippedLiterals()
    {
        const string source = """
            public static class Lib
            {
                public static void Noop() { }
                public static string GetSecret() => "DroppedMethodSecret";
                public static int GetMagic() => 424242;
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var lib = module.Types.Single(t => t.Name == "Lib");
        var noop = lib.FindMethod("Noop")!;
        var getSecret = lib.FindMethod("GetSecret")!;
        var getMagic = lib.FindMethod("GetMagic")!;

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ConstantEncryption = { Enabled = true },
            Virtualization = { Enabled = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        // Both were initially selected for VM, so String/Constant encryption skipped them.
        getSecret.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "DroppedMethodSecret"));
        getMagic.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldc_I4 && Equals(i.Operand, 424242));

        // Simulate an unexpected mid-pipeline mutation blowing up both methods beyond u16 branch offsets.
        BlowUpMethodPastU16Limit(getSecret, noop);
        BlowUpMethodPastU16Limit(getMagic, noop);

        var vmResult = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        vmResult.Success.ShouldBeTrue(vmResult.ErrorMessage);

        // Both dropped at EncodeFinal, and fallback re-encrypted their literals!
        getSecret.Body.Instructions.ShouldNotContain(
            i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "DroppedMethodSecret"));
        getMagic.Body.Instructions.ShouldNotContain(
            i => i.OpCode == OpCodes.Ldc_I4 && Equals(i.Operand, 424242));

        VmExecuteHarness.Invoke(module, "Lib", "GetSecret").ShouldBe("DroppedMethodSecret");
        VmExecuteHarness.Invoke(module, "Lib", "GetMagic").ShouldBe(424242);
    }

    private static void BlowUpMethodPastU16Limit(MethodDef method, MethodDef target)
    {
        var orig = method.Body.Instructions.ToList();
        var body = new CilBody { InitLocals = method.Body.InitLocals, MaxStack = 8 };
        var tail = orig[0];
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, tail));
        for (var i = 0; i < 25_000; i++)
            body.Instructions.Add(Instruction.Create(OpCodes.Call, target));
        foreach (var instr in orig)
            body.Instructions.Add(instr);
        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static MethodDef AddIntMethod(TypeDef type, string name)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.Int32, type.Module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Add));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);
        return method;
    }

    private static void ReplaceBody(ModuleDef module, string typeName, string methodName, Action<CilBody> fill)
    {
        var method = VmFixHarness.Find(module, typeName, methodName);
        var body = new CilBody { InitLocals = true, MaxStack = 8 };
        fill(body);
        body.UpdateInstructionOffsets();
        method.Body = body;
    }
}
