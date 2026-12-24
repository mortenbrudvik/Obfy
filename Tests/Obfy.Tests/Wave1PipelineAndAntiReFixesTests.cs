using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using FieldAttributes = dnlib.DotNet.FieldAttributes;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public class Wave1PipelineAndAntiReFixesTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave1a");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region OBF-001: <Module>.cctor Ordering & MaxStack Guard

    [Fact]
    public async Task ModuleInitializer_PipelineOrder_RunsAntiDebugAntiDumpAntiTamperBeforeMethodEncryption_AndPreservesMaxStack()
    {
        var depPath = CoreServicesTestSupport.CompileLibrary(
            _dir,
            "InitOrderDep",
            "public static class InitOrderDep { public static int Value() => 1; }");

        const string source = """
            using System.Runtime.CompilerServices;

            public static class Target
            {
                public static int InitValue;

                [ModuleInitializer]
                internal static void Init()
                {
                    InitValue = 42;
                }

                public static int Compute(int x) => x + InitValue + InitOrderDep.Value();
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "InitOrder", source, depPath);
        var outputPath = Path.Combine(_dir, "InitOrder.obf.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();

        var settings = CoreServicesTestSupport.AllOff();
        settings.DependencyEmbedding.Enabled = true;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDump = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;
        settings.Protection.MethodEncryption = true;

        var context = await processor.LoadAsync(inputPath, settings);
        var origCctor = context.Module!.GlobalType.FindStaticConstructor()!;
        origCctor.Body.KeepOldMaxStack = true;
        origCctor.Body.MaxStack = 1;

        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var cctor = context.Module.GlobalType.FindStaticConstructor()!;
        cctor.Body.MaxStack.ShouldBeGreaterThanOrEqualTo((ushort)8);

        var leadingCalls = cctor.Body.Instructions
            .Take(5)
            .Select(i => (i.OpCode.Code, Target: i.Operand is IMethod m ? $"{m.DeclaringType.Name}.{m.Name}" : null))
            .ToList();

        leadingCalls.ShouldBe(
        [
            (Code.Call, "<Embed>.Register"),
            (Code.Call, "<AntiDebug>.Check"),
            (Code.Call, "<AntiDump>.Wipe"),
            (Code.Call, "<AntiTamper>.Verify"),
            (Code.Call, "<MethodCrypt>.DecryptBodies")
        ]);

        // Original user [ModuleInitializer] call remains after all injected runtime checks.
        cctor.Body.Instructions[5].OpCode.Code.ShouldBe(Code.Call);
        ((IMethod)cctor.Body.Instructions[5].Operand!).Name.String.ShouldBe("Init");

        await processor.SaveAsync(context, outputPath);
        File.Exists(outputPath).ShouldBeTrue();
    }

    [Fact]
    public void RuntimeInjection_EnsureModuleInitializerMaxStack_RespectsKeepOldMaxStack()
    {
        var keptLow = new CilBody { KeepOldMaxStack = true, MaxStack = 1 };
        RuntimeInjection.EnsureModuleInitializerMaxStack(keptLow);
        keptLow.MaxStack.ShouldBe((ushort)8);

        var keptHigh = new CilBody { KeepOldMaxStack = true, MaxStack = 16 };
        RuntimeInjection.EnsureModuleInitializerMaxStack(keptHigh);
        keptHigh.MaxStack.ShouldBe((ushort)16);

        var recomputed = new CilBody { KeepOldMaxStack = false, MaxStack = 1 };
        RuntimeInjection.EnsureModuleInitializerMaxStack(recomputed);
        recomputed.MaxStack.ShouldBe((ushort)1);
    }

    [Fact]
    public void RuntimeInjection_AppendHelperModuleInitializerCall_InsertsAfterHelpersBeforeUserCode()
    {
        var module = CreateNetModule("AppendHelperOrder");
        var context = PipelineContext.ForAssembly(module, CoreServicesTestSupport.AllOff());

        var userType = new TypeDefUser("App", "UserInit", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(userType);
        var userInit = CreateVoidStaticMethod(userType, "Start");

        var cctor = ObfuscatorHelpers.FindOrCreateModuleInitializer(module);
        cctor.Body.Instructions.Insert(0, Instruction.Create(OpCodes.Call, userInit));

        var firstHelper = new TypeDefUser("Obfy.Runtime", "<First>", module.CorLibTypes.Object.TypeDefOrRef);
        RuntimeInjection.AddType(context, firstHelper);
        var firstMethod = CreateVoidStaticMethod(firstHelper, "RunFirst");

        var secondHelper = new TypeDefUser("Obfy.Runtime", "<Second>", module.CorLibTypes.Object.TypeDefOrRef);
        RuntimeInjection.AddType(context, secondHelper);
        var secondMethod = CreateVoidStaticMethod(secondHelper, "RunSecond");

        RuntimeInjection.AppendHelperModuleInitializerCall(context, module, firstMethod);
        RuntimeInjection.AppendHelperModuleInitializerCall(context, module, secondMethod);

        cctor.Body.Instructions.Select(i => i.Operand is IMethod m ? m.Name.String : i.OpCode.Name).ToArray()
            .ShouldBe(["RunFirst", "RunSecond", "Start", "ret"]);
    }

    #endregion

    #region OBF-002: AntiDebug _nativeProbe Cache & .cctor Body Guard

    [Fact]
    public async Task AntiDebug_Check_CachesNativeProbeResult_AndThrowsAtMostOnceOnMissingDll()
    {
        const string source = """
            public static class ProbeTarget
            {
                public static int Add(int a, int b) => a + b;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AntiDebugProbe", source);
        var outputPath = Path.Combine(_dir, "AntiDebugProbe.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.AntiDebug = true;
            var context = PipelineContext.ForAssembly(module, settings);

            var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var antiDebug = module.Types.Single(t => t.Name == "<AntiDebug>");
            var probeField = antiDebug.Fields.SingleOrDefault(f => f.Name == "_nativeProbe");
            probeField.ShouldNotBeNull();
            probeField!.IsStatic.ShouldBeTrue();
            probeField.FieldType.ElementType.ShouldBe(ElementType.I4);

            var check = antiDebug.FindMethod("Check")!;
            var ins = check.Body.Instructions;
            var ldsfldIdx = ins.ToList().FindIndex(i =>
                i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_nativeProbe");
            ldsfldIdx.ShouldBeGreaterThanOrEqualTo(0);
            ins[ldsfldIdx + 1].OpCode.ShouldBe(OpCodes.Ldc_I4_0);
            ins[ldsfldIdx + 2].OpCode.ShouldBe(OpCodes.Blt);

            ins.Count(i => i.OpCode == OpCodes.Stsfld && i.Operand is IField f && f.Name == "_nativeProbe")
                .ShouldBe(3);

            // Force DllNotFoundException regardless of host OS to verify once-per-process caching at runtime.
            foreach (var pinvoke in antiDebug.Methods.Where(m => m.IsPinvokeImpl))
                pinvoke.ImplMap!.Module.Name = "missing_obfy_probe_test_dll";

            module.Write(outputPath);
        }

        if (Debugger.IsAttached || Debugger.IsLogging())
            return;

        var callerThreadId = Environment.CurrentManagedThreadId;
        var dllNotFoundCount = 0;
        EventHandler<FirstChanceExceptionEventArgs> handler = (_, args) =>
        {
            if (Environment.CurrentManagedThreadId == callerThreadId &&
                args.Exception is DllNotFoundException dnf &&
                dnf.Message.Contains("missing_obfy_probe_test_dll", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref dllNotFoundCount);
            }
        };

        AppDomain.CurrentDomain.FirstChanceException += handler;
        try
        {
            var alc = new AssemblyLoadContext($"antidbg-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(outputPath);
                var add = asm.GetType("ProbeTarget")!.GetMethod("Add")!;
                for (var i = 0; i < 20; i++)
                    ((int)add.Invoke(null, [i, 1])!).ShouldBe(i + 1);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= handler;
        }

        dllNotFoundCount.ShouldBe(OperatingSystem.IsLinux() ? 0 : 1);
    }

    [Fact]
    public async Task AntiDebug_FailsWhenModuleInitializerHasNoBody()
    {
        var module = CreateNetModule("AntiDebugNoBody");
        var global = module.GlobalType ?? new TypeDefUser("", "<Module>", null)
        {
            Attributes = TypeAttributes.NotPublic
        };
        if (module.GlobalType is null)
            module.Types.Insert(0, global);

        foreach (var existing in global.Methods.Where(m => m.IsStaticConstructor || m.Name == ".cctor").ToList())
            global.Methods.Remove(existing);

        global.Methods.Add(new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName));

        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
        var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance).ObfuscateAsync(context);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage!.ShouldContain("no IL body");
    }

    #endregion

    #region OBF-003: ReferenceProxy Unresolved callvirt & Excluded Target Type

    [Fact]
    public async Task ReferenceProxy_SkipsUnresolvedExternalCallvirt_AndEmitsNoLdvirtftn()
    {
        // Part 1: synthetic module with no resolver calling callvirt string.get_Length.
        var synthetic = new ModuleDefUser("Synthetic", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser("Synthetic", new Version(1, 0, 0, 0)).Modules.Add(synthetic);
        var calcType = new TypeDefUser("App", "Calc", synthetic.CorLibTypes.Object.TypeDefOrRef);
        synthetic.Types.Add(calcType);
        var getLen = new MemberRefUser(
            synthetic,
            "get_Length",
            MethodSig.CreateInstance(synthetic.CorLibTypes.Int32),
            synthetic.CorLibTypes.String.TypeDefOrRef);
        var run = new MethodDefUser(
            "Run",
            MethodSig.CreateStatic(synthetic.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldstr, "abc"),
                    Instruction.Create(OpCodes.Callvirt, getLen),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        calcType.Methods.Add(run);

        var synContext = PipelineContext.ForAssembly(synthetic, new ObfySettings
        {
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true }
        });
        (await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
            .ObfuscateAsync(synContext)).Success.ShouldBeTrue();

        run.Body.Instructions[1].OpCode.ShouldBe(OpCodes.Callvirt);
        ((IMethod)run.Body.Instructions[1].Operand!).Name.String.ShouldBe("get_Length");
        synthetic.GetTypes().SelectMany(t => t.Methods)
            .Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .ShouldNotContain(i => i.OpCode == OpCodes.Ldvirtftn);

        // Part 2: compiled assembly calling an unresolvable external non-virtual method via callvirt.
        var buildDir = Path.Combine(_dir, "unres-build");
        var depPath = CoreServicesTestSupport.CompileLibrary(
            buildDir,
            "UnresolvedDep",
            "public class Greeter { public string Echo(string s) => s + \"!\"; }");
        var appPath = CoreServicesTestSupport.CompileLibrary(
            buildDir,
            "AppWithUnresolvedDep",
            "public static class Entry { public static string Run() => new Greeter().Echo(\"hi\"); }",
            depPath);

        // Copy app.dll alone into an isolated directory so UnresolvedDep.dll is absent during obfuscation.
        var obfInput = Path.Combine(_dir, "AppAlone.dll");
        File.Copy(appPath, obfInput);
        var obfOutput = Path.Combine(_dir, "AppAlone.obf.dll");

        using (var appMod = ModuleDefMD.Load(File.ReadAllBytes(obfInput)))
        {
            var ctx = PipelineContext.ForAssembly(appMod, new ObfySettings
            {
                Protection = { ReferenceProxy = true, ProxyExternalCalls = true }
            });
            var res = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
                .ObfuscateAsync(ctx);
            res.Success.ShouldBeTrue(res.ErrorMessage);

            appMod.GetTypes().SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .ShouldNotContain(i => i.OpCode == OpCodes.Ldvirtftn);

            appMod.Write(obfOutput);
        }

        var alc = new AssemblyLoadContext($"unres-{Guid.NewGuid():N}", isCollectible: true);
        alc.Resolving += (_, name) =>
        {
            var candidate = Path.Combine(buildDir, name.Name + ".dll");
            return File.Exists(candidate) ? alc.LoadFromAssemblyPath(candidate) : null;
        };
        try
        {
            var asm = alc.LoadFromAssemblyPath(obfOutput);
            asm.GetType("Entry")!.GetMethod("Run")!.Invoke(null, null).ShouldBe("hi!");
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ReferenceProxy_DoesNotInjectNestedProxyIntoExcludedTargetType()
    {
        var module = CreateNetModule("ExcludedTargetProxy");

        // Case 1: excluded via Exclusions.Types.
        var excludedByConfig = new TypeDefUser("App", "ExcludedCallee", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(excludedByConfig);
        var configSecret = CreateVoidStaticMethod(excludedByConfig, "Secret", MethodAttributes.Private | MethodAttributes.Static);

        // Case 2: excluded via [Obfuscation(Exclude = true)].
        var excludedByAttr = new TypeDefUser("App", "AttrExcludedCallee", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(excludedByAttr);
        AddObfuscationAttribute(excludedByAttr, exclude: true);
        var attrSecret = CreateVoidStaticMethod(excludedByAttr, "Secret", MethodAttributes.Private | MethodAttributes.Static);

        // Case 3: excluded via [Obfuscation(Exclude = true, ApplyToMembers = false)] (must not mutate type with nested <RefProxy>).
        var applyFalseCallee = new TypeDefUser("App", "ApplyFalseExcludedCallee", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(applyFalseCallee);
        AddObfuscationAttribute(applyFalseCallee, exclude: true, applyToMembers: false);
        var applyFalseSecret = CreateVoidStaticMethod(applyFalseCallee, "Secret", MethodAttributes.Private | MethodAttributes.Static);

        // Active caller invoking private targets (requires ProxyHome.Nested if proxied).
        var active = new TypeDefUser("App", "ActiveCaller", module.CorLibTypes.Object.TypeDefOrRef);
        var run = new MethodDefUser(
            "Run",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Call, configSecret),
                    Instruction.Create(OpCodes.Call, attrSecret),
                    Instruction.Create(OpCodes.Call, applyFalseSecret),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        active.Methods.Add(run);
        module.Types.Add(active);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.ReferenceProxy = true;
        settings.Exclusions.Types.Add("ExcludedCallee");

        var context = PipelineContext.ForAssembly(module, settings);
        var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        excludedByConfig.NestedTypes.ShouldBeEmpty();
        excludedByAttr.NestedTypes.ShouldBeEmpty();
        applyFalseCallee.NestedTypes.ShouldBeEmpty();
        run.Body.Instructions[0].Operand.ShouldBeSameAs(configSecret);
        run.Body.Instructions[1].Operand.ShouldBeSameAs(attrSecret);
        run.Body.Instructions[2].Operand.ShouldBeSameAs(applyFalseSecret);
    }

    #endregion

    #region OBF-004: AssemblyProcessor.LoadAsync Module.Location & PostSearchPaths

    [Fact]
    public async Task AssemblyProcessor_LoadAsync_SetsLocationAndResolvesSiblingAssemblies()
    {
        var siblingDir = Path.Combine(_dir, "sibling-res");
        var siblingPath = CoreServicesTestSupport.CompileLibrary(
            siblingDir,
            "SiblingApi",
            """
            public class SiblingService
            {
                public int NonVirtualAdd(int x) => x + 30;
                public virtual int VirtualAdd(int x) => x + 10;
            }
            """);

        var appPath = CoreServicesTestSupport.CompileLibrary(
            siblingDir,
            "AppConsumer",
            """
            public static class Consumer
            {
                public static int Compute(int seed)
                {
                    var svc = new SiblingService();
                    return svc.NonVirtualAdd(seed) + svc.VirtualAdd(seed);
                }
            }
            """,
            siblingPath);

        var processor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.ReferenceProxy = true;
        settings.Protection.ProxyExternalCalls = true;

        var context = await processor.LoadAsync(appPath, settings);
        var module = context.Module!;

        module.Location.ShouldBe(Path.GetFullPath(appPath));
        var resolver = (AssemblyResolver)module.Context.AssemblyResolver;
        resolver.PostSearchPaths.ShouldContain(Path.GetDirectoryName(Path.GetFullPath(appPath))!);

        var compute = module.Types.Single(t => t.Name == "Consumer").FindMethod("Compute")!;
        var callvirts = compute.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is IMethod)
            .Select(i => (IMethod)i.Operand!)
            .ToList();
        callvirts.Count.ShouldBe(2);
        foreach (var target in callvirts)
            target.ResolveMethodDef().ShouldNotBeNull(target.FullName);

        var proxyResult = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
            .ObfuscateAsync(context);
        proxyResult.Success.ShouldBeTrue(proxyResult.ErrorMessage);

        var proxyCalls = compute.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m &&
                        m.DeclaringType?.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal) == true)
            .Select(i => ((IMethod)i.Operand!).ResolveMethodDef()!)
            .ToList();
        proxyCalls.Count.ShouldBe(3);
        proxyCalls.ShouldContain(m => m.Body.Instructions.Any(i => i.OpCode == OpCodes.Newobj));

        var nonVirtProxy = proxyCalls.Single(m => m.Body.Instructions.Any(i => i.OpCode == OpCodes.Throw));
        nonVirtProxy.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldvirtftn);
        nonVirtProxy.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldelem_I);
        nonVirtProxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldftn);
        nonVirtProxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Calli);
        nonVirtProxy.DeclaringType.FindStaticConstructor().ShouldBeNull();

        var virtProxy = proxyCalls.Single(m => m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldvirtftn));
        virtProxy.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldvirtftn && i.Operand is IMethod t && t.Name == "VirtualAdd").ShouldBeTrue();

        var outputPath = Path.Combine(siblingDir, "AppConsumer.obf.dll");
        await processor.SaveAsync(context, outputPath);

        var alc = new AssemblyLoadContext($"obf004-{Guid.NewGuid():N}", isCollectible: true);
        alc.Resolving += (_, name) =>
        {
            var candidate = Path.Combine(siblingDir, name.Name + ".dll");
            return File.Exists(candidate) ? alc.LoadFromAssemblyPath(candidate) : null;
        };
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            ((int)asm.GetType("Consumer")!.GetMethod("Compute")!.Invoke(null, [1])!).ShouldBe(42);
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region OBF-005: ControlFlow tail.call+ret, Code.Jmp, Intensity=0 & Alloc Caching

    [Theory]
    [InlineData(ControlFlowMode.Switch)]
    [InlineData(ControlFlowMode.OpaquePredicate)]
    [InlineData(ControlFlowMode.Combined)]
    public async Task ControlFlow_PreservesTailCallImmediatelyBeforeRet_AndExecutesCleanly(ControlFlowMode mode)
    {
        var module = CreateNetModule($"TailCall_{mode}");
        var type = new TypeDefUser("App", "TailHost", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        var intHelper = new MethodDefUser(
            "DoubleIt",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldc_I4_2),
                    Instruction.Create(OpCodes.Mul),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(intHelper);

        var sideField = new FieldDefUser("LastVoid", new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Public | FieldAttributes.Static);
        type.Fields.Add(sideField);

        var voidHelper = new MethodDefUser(
            "RecordIt",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Stsfld, sideField),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(voidHelper);

        // 1) Branching method with value-returning tail. call + ret (can be flattened by ControlFlowFlattener).
        var branchIntTail = new MethodDefUser(
            "BranchIntTail",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var elseBlock = Instruction.Create(OpCodes.Ldarg_0);
        branchIntTail.Body = new CilBody
        {
            Instructions =
            {
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldc_I4_0),
                Instruction.Create(OpCodes.Bgt, elseBlock),
                Instruction.Create(OpCodes.Ldc_I4_M1),
                Instruction.Create(OpCodes.Ret),
                elseBlock,
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.Add),
                Instruction.Create(OpCodes.Tailcall),
                Instruction.Create(OpCodes.Call, intHelper),
                Instruction.Create(OpCodes.Ret)
            }
        };
        type.Methods.Add(branchIntTail);

        // 2) Void tail. call + ret with an explicit branch targeting ret (previously split leader or inserted predicate).
        var retTargetVoid = Instruction.Create(OpCodes.Ret);
        var branchToVoidRet = new MethodDefUser(
            "BranchToVoidTailRet",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldc_I4_0),
                    Instruction.Create(OpCodes.Ble, retTargetVoid),
                    Instruction.Create(OpCodes.Ldc_I4_0),
                    Instruction.Create(OpCodes.Pop),
                    Instruction.Create(OpCodes.Ldc_I4_0),
                    Instruction.Create(OpCodes.Pop),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Tailcall),
                    Instruction.Create(OpCodes.Call, voidHelper),
                    retTargetVoid
                }
            }
        };
        type.Methods.Add(branchToVoidRet);

        // 3) Linear void method ending in tail. call + ret (hits FlattenLinearMethod + ApplyOpaquePredicates).
        var linearVoidTail = new MethodDefUser(
            "LinearVoidTail",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Stsfld, sideField),
                    Instruction.Create(OpCodes.Ldsfld, sideField),
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Add),
                    Instruction.Create(OpCodes.Stsfld, sideField),
                    Instruction.Create(OpCodes.Ldsfld, sideField),
                    Instruction.Create(OpCodes.Tailcall),
                    Instruction.Create(OpCodes.Call, voidHelper),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(linearVoidTail);

        // 4) Early void tail. call + ret inside an if branch (so ret is at i < instructions.Count - 1).
        var skipEarly = Instruction.Create(OpCodes.Ldarg_0);
        var earlyVoidTail = new MethodDefUser(
            "EarlyVoidTail",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldc_I4, 10),
                    Instruction.Create(OpCodes.Ble, skipEarly),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Tailcall),
                    Instruction.Create(OpCodes.Call, voidHelper),
                    Instruction.Create(OpCodes.Ret),
                    skipEarly,
                    Instruction.Create(OpCodes.Ldc_I4, 99),
                    Instruction.Create(OpCodes.Add),
                    Instruction.Create(OpCodes.Stsfld, sideField),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(earlyVoidTail);

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = mode;
        settings.ControlFlow.Intensity = 100;

        var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 42);
        var result = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        foreach (var method in new[] { branchIntTail, branchToVoidRet, linearVoidTail, earlyVoidTail })
        {
            var ins = method.Body.Instructions;
            var tailIndices = ins
                .Select((instr, idx) => (instr, idx))
                .Where(t => t.instr.OpCode.Code == Code.Tailcall)
                .Select(t => t.idx)
                .ToList();
            tailIndices.ShouldNotBeEmpty(method.Name.String);
            foreach (var idx in tailIndices)
            {
                (idx + 2).ShouldBeLessThan(ins.Count);
                ins[idx + 1].OpCode.FlowControl.ShouldBe(FlowControl.Call);
                ins[idx + 2].OpCode.Code.ShouldBe(Code.Ret);
            }
        }

        var outputPath = Path.Combine(_dir, $"TailCall_{mode}.dll");
        module.Write(outputPath);

        var alc = new AssemblyLoadContext($"tail-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var host = asm.GetType("App.TailHost")!;
            var lastVoid = host.GetField("LastVoid")!;

            ((int)host.GetMethod("BranchIntTail")!.Invoke(null, [-5])!).ShouldBe(-1);
            ((int)host.GetMethod("BranchIntTail")!.Invoke(null, [10])!).ShouldBe(22);

            lastVoid.SetValue(null, 0);
            host.GetMethod("BranchToVoidTailRet")!.Invoke(null, [-1]);
            lastVoid.GetValue(null).ShouldBe(0);
            host.GetMethod("BranchToVoidTailRet")!.Invoke(null, [7]);
            lastVoid.GetValue(null).ShouldBe(7);

            host.GetMethod("LinearVoidTail")!.Invoke(null, [5]);
            lastVoid.GetValue(null).ShouldBe(6);

            host.GetMethod("EarlyVoidTail")!.Invoke(null, [15]);
            lastVoid.GetValue(null).ShouldBe(15);
            host.GetMethod("EarlyVoidTail")!.Invoke(null, [1]);
            lastVoid.GetValue(null).ShouldBe(100);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ControlFlow_RejectsCodeJmpInFlattener_AndCollectLeadersTreatsJmpAsTerminator()
    {
        var module = CreateNetModule("JmpTest");
        var type = new TypeDefUser("App", "JmpHost", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(type);

        var target = CreateVoidStaticMethod(type, "Target");
        var jmpMethod = new MethodDefUser(
            "Jump",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        var branchTarget = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, branchTarget));
        body.Instructions.Add(Instruction.Create(OpCodes.Jmp, target));
        body.Instructions.Add(branchTarget);
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        jmpMethod.Body = body;
        type.Methods.Add(jmpMethod);

        // CollectLeaders treats Code.Jmp (index 2) as a block terminator, starting a leader at index 3.
        var leaders = ControlFlowFlattener.CollectLeaders(body.Instructions);
        leaders.ShouldContain(3);

        // Verify Flatten refuses Code.Jmp without modifying instructions or variables.
        var originalInstructions = body.Instructions.ToList();
        ControlFlowFlattener.Flatten(jmpMethod, new Random(1)).ShouldBeFalse();
        body.Instructions.ToList().ShouldBe(originalInstructions);
        body.Variables.ShouldBeEmpty();

        // Even via ControlFlowObfuscator Switch mode, Code.Jmp is left untouched.
        var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 1);
        var result = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        }));
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(0);
        body.Instructions.ToList().ShouldBe(originalInstructions);
    }

    [Theory]
    [InlineData(ControlFlowMode.Switch)]
    [InlineData(ControlFlowMode.OpaquePredicate)]
    [InlineData(ControlFlowMode.Combined)]
    public async Task ControlFlow_IntensityZero_NeverModifiesAnyMethod(ControlFlowMode mode)
    {
        var module = CreateNetModule($"IntensityZero_{mode}");
        var type = new TypeDefUser("App", "Many", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(type);

        var snapshots = new List<(MethodDef Method, int Count)>();
        for (var m = 0; m < 500; m++)
        {
            var method = new MethodDefUser(
                $"M{m}",
                MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
                MethodImplAttributes.IL,
                MethodAttributes.Private | MethodAttributes.Static);
            var body = new CilBody { InitLocals = true };
            var x = new Local(module.CorLibTypes.Int32);
            body.Variables.Add(x);

            if (m % 2 == 0)
            {
                var elseTarget = Instruction.Create(OpCodes.Ldarg_0);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Bgt, elseTarget));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                body.Instructions.Add(elseTarget);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            }
            else
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
                for (var k = 0; k < 4; k++)
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                    body.Instructions.Add(Instruction.Create(OpCodes.Add));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
                }
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            }

            method.Body = body;
            type.Methods.Add(method);
            snapshots.Add((method, body.Instructions.Count));
        }

        var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 7);
        var result = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = mode, Intensity = 0 }
        }));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(0);
        foreach (var (method, count) in snapshots)
            method.Body.Instructions.Count.ShouldBe(count);
    }

    [Fact]
    public async Task ControlFlow_OpaquePredicate_ReusesCachedMemberRefsAcrossSites()
    {
        var module = CreateNetModule("PredicateRefCache");
        var type = new TypeDefUser("App", "Host", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(type);

        var method = new MethodDefUser(
            "Long",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        var x = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(x);
        for (var i = 0; i < 30; i++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        }
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;
        type.Methods.Add(method);

        var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 123);
        var result = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 }
        }));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var memberRefsByName = method.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Call && i.Operand is MemberRef)
            .Select(i => (MemberRef)i.Operand!)
            .GroupBy(m => m.Name.String)
            .ToList();
        memberRefsByName.ShouldNotBeEmpty();
        foreach (var group in memberRefsByName)
            group.Distinct(ReferenceEqualityComparer.Instance).Count().ShouldBe(1);
    }

    #endregion

    #region OBF-006: AntiTamper FindHashOffset Uniqueness & Obfy.Core Non-Contiguous Magic

    [Fact]
    public void AssemblyHashComputer_FindHashOffset_ThrowsOnDuplicateMarker()
    {
        var buffer = new byte[256];
        Buffer.BlockCopy(AssemblyHashComputer.Magic, 0, buffer, 16, AssemblyHashComputer.Magic.Length);
        Buffer.BlockCopy(AssemblyHashComputer.Magic, 0, buffer, 128, AssemblyHashComputer.Magic.Length);

        var ex = Should.Throw<InvalidOperationException>(() => AssemblyHashComputer.FindHashOffset(buffer));
        ex.Message.ShouldContain("more than once");
    }

    [Fact]
    public void AssemblyHashComputer_Magic_IsNotContiguousLiteralInObfyCoreBinary()
    {
        var corePath = typeof(AssemblyHashComputer).Assembly.Location;
        var coreBytes = File.ReadAllBytes(corePath);

        coreBytes.AsSpan().IndexOf(AssemblyHashComputer.Magic).ShouldBe(-1);
        AssemblyHashComputer.FindHashOffset(coreBytes).ShouldBe(-1);
    }

    [Fact]
    public async Task AntiTamper_SaveFailsOnDuplicateMagic_AndRuntimeVerifyRejectsInjectedDuplicateMarker()
    {
        const string source = """
            public static class TamperHost
            {
                public static int Value() => 77;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "DupTamper", source);
        var processor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);

        // 1) OBF-006: Input assembly already carrying the static Magic bytes in a user RVA field
        //    now succeeds cleanly because anti-tamper uses a per-build random marker and metadata/RVA resolution.
        var dupOutput = Path.Combine(_dir, "DupTamper.dup.dll");
        var dupSettings = CoreServicesTestSupport.AllOff();
        dupSettings.Protection.AntiTamper.Enabled = true;
        dupSettings.Protection.AntiTamper.CheckModuleInitializer = true;
        var dupContext = await processor.LoadAsync(inputPath, dupSettings);
        var hostType = dupContext.Module!.Types.Single(t => t.Name == "TamperHost");
        var rvaStruct = new TypeDefUser(UTF8String.Empty, "<DupBlob>",
            FrameworkReferences.Type(dupContext.Module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            ClassLayout = new ClassLayoutUser(1, (uint)AssemblyHashComputer.BlobSize)
        };
        hostType.NestedTypes.Add(rvaStruct);
        hostType.Fields.Add(new FieldDefUser(
            "_existingMagic",
            new FieldSig(rvaStruct.ToTypeSig()),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            // Distinct payload from <AntiTamperBlob>._blob so dnlib does not deduplicate both FieldRVA chunks.
            InitialValue = AssemblyHashComputer.Magic.Concat(Enumerable.Repeat((byte)0xA5, AssemblyHashComputer.HashSize)).ToArray()
        });

        var antiTamper = new AntiTamperObfuscator(NullLogger<AntiTamperObfuscator>.Instance);
        (await antiTamper.ObfuscateAsync(dupContext)).Success.ShouldBeTrue();
        await processor.SaveAsync(dupContext, dupOutput);
        var nonCollisionAlc = new AssemblyLoadContext($"at-ok-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = nonCollisionAlc.LoadFromAssemblyPath(dupOutput);
            var value = asm.GetType("TamperHost")!.GetMethod("Value")!.Invoke(null, null);
            value.ShouldBe(77);
        }
        finally
        {
            nonCollisionAlc.Unload();
        }

        // 2) Validly protected assembly tampered with a second per-build marker causes runtime FindHashOffset to return -1,
        //    and AssemblyHashComputer.FindHashOffset still throws on duplicate static Magic.
        var validOutput = Path.Combine(_dir, "DupTamper.valid.dll");
        var validContext = await processor.LoadAsync(inputPath, dupSettings);
        (await antiTamper.ObfuscateAsync(validContext)).Success.ShouldBeTrue();
        await processor.SaveAsync(validContext, validOutput);

        var bytes = File.ReadAllBytes(validOutput);
        var singleOffset = AssemblyHashComputer.FindHashOffset(bytes);
        singleOffset.ShouldBeGreaterThan(0);

        var perBuildMarker = validContext.AntiTamperMetadata?.Marker;
        perBuildMarker.ShouldNotBeNull();
        perBuildMarker!.Length.ShouldBe(AssemblyHashComputer.MagicSize);

        // Append a trailing duplicate per-build marker+hash slot; runtime FindHashOffset must reject ambiguity (-1).
        var tamperedBytes = bytes.Concat(perBuildMarker).Concat(new byte[AssemblyHashComputer.HashSize]).ToArray();
        // Duplicate static Magic still throws from AssemblyHashComputer.FindHashOffset.
        var duplicateStaticBytes = bytes
            .Concat(AssemblyHashComputer.Magic).Concat(new byte[AssemblyHashComputer.HashSize])
            .Concat(AssemblyHashComputer.Magic).Concat(new byte[AssemblyHashComputer.HashSize])
            .ToArray();
        Should.Throw<InvalidOperationException>(() => AssemblyHashComputer.FindHashOffset(duplicateStaticBytes));

        var alc = new AssemblyLoadContext($"at-dup-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(validOutput);
            var atType = asm.GetTypes().Single(t => t.Name == "<AntiTamper>");
            var findOffsetMethod = atType.GetMethod("FindHashOffset", BindingFlags.NonPublic | BindingFlags.Static)!;
            ((int)findOffsetMethod.Invoke(null, [bytes])!).ShouldBe(singleOffset);
            ((int)findOffsetMethod.Invoke(null, [tamperedBytes])!).ShouldBe(-1);
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region OBF-015: AntiDecompiler Decoy .ctor(string) / Dedup & AntiDump DebugSize + FlushInstructionCache

    [Fact]
    public async Task AntiDecompiler_AddNamedDecoy_MatchesStringConstructorOnly()
    {
        var module = CreateNetModule("DecoyCtors");
        var attrBase = FrameworkReferences.Type(module, "System", "Attribute");

        // ConfusedByAttribute exists with ONLY a parameterless .ctor() -> must be skipped safely.
        var confused = new TypeDefUser("", AntiDecompilerObfuscator.ConfusedByAttributeName, attrBase)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed
        };
        var confusedParamless = new MethodDefUser(
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        confused.Methods.Add(confusedParamless);
        module.Types.Add(confused);

        // DotfuscatorAttribute exists with .ctor() FIRST and .ctor(string) SECOND -> must select .ctor(string).
        var dotfuscator = new TypeDefUser("", AntiDecompilerObfuscator.DotfuscatorAttributeName, attrBase)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed
        };
        var dotParamless = new MethodDefUser(
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        var dotStringCtor = new MethodDefUser(
            ".ctor",
            MethodSig.CreateInstance(
                module.CorLibTypes.Void,
                new CModOptSig(FrameworkReferences.Type(module, "System.Runtime.CompilerServices", "IsConst"), module.CorLibTypes.String)),
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        dotfuscator.Methods.Add(dotParamless);
        dotfuscator.Methods.Add(dotStringCtor);
        module.Types.Add(dotfuscator);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDecompiler.Enabled = true;
        settings.Protection.AntiDecompiler.AddSuppressIldasmAttribute = false;
        settings.Protection.AntiDecompiler.InjectJunkTypes = false;
        settings.Protection.AntiDecompiler.AddDecoyAttributes = true;

        var result = await new AntiDecompilerObfuscator(NullLogger<AntiDecompilerObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(1);

        module.Assembly.CustomAttributes.ShouldNotContain(a =>
            a.AttributeType.Name == AntiDecompilerObfuscator.ConfusedByAttributeName);
        var dotAttr = module.Assembly.CustomAttributes.Single(a =>
            a.AttributeType.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName);
        dotAttr.Constructor.ShouldBeSameAs(dotStringCtor);
    }

    [Fact]
    public async Task AntiDecompiler_InjectJunkTypes_ProducesDistinctTypeFieldAndMethodNames()
    {
        var module = CreateNetModule("UniqueJunkNames");
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDecompiler.Enabled = true;
        settings.Protection.AntiDecompiler.AddSuppressIldasmAttribute = false;
        settings.Protection.AntiDecompiler.AddDecoyAttributes = false;
        settings.Protection.AntiDecompiler.InjectJunkTypes = true;
        settings.Protection.AntiDecompiler.JunkTypeCount = 50;
        settings.Protection.AntiDecompiler.JunkMethodsPerType = 20;

        var result = await new AntiDecompilerObfuscator(NullLogger<AntiDecompilerObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var junkTypes = module.Types.Where(t => !t.IsGlobalModuleType).ToList();
        junkTypes.Count.ShouldBe(50);
        junkTypes.Select(t => t.Name.String).Distinct(StringComparer.Ordinal).Count().ShouldBe(50);
        junkTypes.Select(t => t.FullName).Distinct(StringComparer.Ordinal).Count().ShouldBe(50);

        foreach (var junk in junkTypes)
        {
            junk.Fields.Count.ShouldBe(3);
            junk.Fields.Select(f => f.Name.String).Distinct(StringComparer.Ordinal).Count().ShouldBe(3);

            junk.Methods.Count.ShouldBe(21); // 20 junk methods + .cctor
            junk.Methods.Select(m => m.Name.String).Distinct(StringComparer.Ordinal).Count().ShouldBe(21);
        }
    }

    [Fact]
    public async Task AntiDump_ZeroesDebugDirectorySizeAndCallsFlushInstructionCache()
    {
        var module = CreateNetModule("AntiDumpHardened");
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDump = true;

        var result = await new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var antiDump = module.Types.Single(t => t.Name == "<AntiDump>");

        // Debug directory RVA (+48) and Size (+52) are both zeroed in Wipe().
        var wipe = antiDump.FindMethod("Wipe")!;
        var wipeLdcValues = wipe.Body.Instructions
            .Where(i => i.IsLdcI4())
            .Select(i => i.GetLdcI4Value())
            .ToList();
        wipeLdcValues.ShouldContain(48);
        wipeLdcValues.ShouldContain(52);

        // FlushInstructionCache and GetCurrentProcess P/Invokes exist and are called in NeutralizeDumpers().
        var getProc = antiDump.FindMethod("GetCurrentProcess");
        getProc.ShouldNotBeNull();
        getProc!.IsPinvokeImpl.ShouldBeTrue();
        getProc.MethodSig.RetType.ElementType.ShouldBe(ElementType.I);

        var flush = antiDump.FindMethod("FlushInstructionCache");
        flush.ShouldNotBeNull();
        flush!.IsPinvokeImpl.ShouldBeTrue();
        flush.MethodSig.RetType.ElementType.ShouldBe(ElementType.Boolean);
        flush.MethodSig.Params.Select(p => p.ElementType).ToArray()
            .ShouldBe([ElementType.I, ElementType.I, ElementType.U]);

        var neutralize = antiDump.FindMethod("NeutralizeDumpers")!;
        var callNames = neutralize.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Call && i.Operand is IMethod)
            .Select(i => ((IMethod)i.Operand!).Name.String)
            .ToList();
        var lastWrite = neutralize.Body.Instructions
            .Select((instr, idx) => (instr, idx))
            .Last(t => t.instr.OpCode == OpCodes.Call && t.instr.Operand is IMethod m &&
                       (m.Name == "WriteInt32" || m.Name == "WriteInt64"))
            .idx;
        var flushCallIdx = neutralize.Body.Instructions
            .Select((instr, idx) => (instr, idx))
            .First(t => t.instr.OpCode == OpCodes.Call && t.instr.Operand is IMethod m && m.Name == "FlushInstructionCache")
            .idx;

        callNames.ShouldContain("GetCurrentProcess");
        callNames.ShouldContain("FlushInstructionCache");
        flushCallIdx.ShouldBeGreaterThan(lastWrite);
    }

    #endregion

    #region Helpers

    private static ModuleDefUser CreateNetModule(string name)
    {
        var module = new ModuleDefUser(
            name,
            Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a"), UTF8String.Empty));
        new AssemblyDefUser(name, new Version(1, 0, 0, 0)).Modules.Add(module);
        return module;
    }

    private static MethodDefUser CreateVoidStaticMethod(
        TypeDef owner,
        string name,
        MethodAttributes attributes = MethodAttributes.Public | MethodAttributes.Static)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(owner.Module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            attributes)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        owner.Methods.Add(method);
        return method;
    }

    private static void AddObfuscationAttribute(IHasCustomAttribute target, bool exclude, bool? applyToMembers = null)
    {
        var module = ((TypeDef)target).Module;
        var attrType = FrameworkReferences.Type(module, "System.Reflection", "ObfuscationAttribute");
        var ctor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), attrType);
        var attr = new CustomAttribute(ctor);
        attr.NamedArguments.Add(new CANamedArgument(
            isField: false, module.CorLibTypes.Boolean, "Exclude",
            new CAArgument(module.CorLibTypes.Boolean, exclude)));
        if (applyToMembers.HasValue)
        {
            attr.NamedArguments.Add(new CANamedArgument(
                isField: false, module.CorLibTypes.Boolean, "ApplyToMembers",
                new CAArgument(module.CorLibTypes.Boolean, applyToMembers.Value)));
        }
        target.CustomAttributes.Add(attr);
    }

    #endregion
}
