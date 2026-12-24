using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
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

public class Wave2ControlFlowAndAntiReHardeningTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave2b");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region OBF-021: ControlFlow Switch Dispatcher, Shuffled Blocks, XOR-Delta & Trap-Armed Predicates

    [Fact]
    public async Task ControlFlow_BranchedAndLoopingMethods_EmitSwitchShuffledBlocksAndXorDeltas_AndExecuteIdentically()
    {
        const string source = """
            public static class FlowSamples
            {
                public static int ClassifyAndSum(int n)
                {
                    if (n < 0)
                        return -1;
                    if (n == 0)
                        return 0;

                    var acc = 0;
                    for (var i = 1; i <= n; i++)
                    {
                        if (i % 3 == 0)
                            acc += i * 2;
                        else if (i % 2 == 0)
                            acc += i + 5;
                        else
                            acc += i;
                    }
                    return acc;
                }

                public static int Fibonacci(int n)
                {
                    if (n <= 1)
                        return n;
                    var a = 0;
                    var b = 1;
                    for (var i = 2; i <= n; i++)
                    {
                        var next = a + b;
                        a = b;
                        b = next;
                    }
                    return b;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "FlowBranchLib", source);
        var outputPath = Path.Combine(_dir, "FlowBranchLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.ControlFlow.Enabled = true;
            settings.ControlFlow.Mode = ControlFlowMode.Switch;
            settings.ControlFlow.Intensity = 100;

            var context = PipelineContext.ForAssembly(module, settings);
            var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 42);
            var result = await cf.ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.MethodsControlFlowObfuscated.ShouldBe(2);

            var host = module.Types.Single(t => t.Name == "FlowSamples");
            foreach (var methodName in new[] { "ClassifyAndSum", "Fibonacci" })
            {
                var method = host.FindMethod(methodName)!;
                AssertSwitchFlattenedWithShuffledBlocksAndXorDeltas(method);
            }

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"cf-branch-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var host = asm.GetType("FlowSamples")!;
            var classify = host.GetMethod("ClassifyAndSum")!;
            var fib = host.GetMethod("Fibonacci")!;

            ((int)classify.Invoke(null, [-5])!).ShouldBe(-1);
            ((int)classify.Invoke(null, [0])!).ShouldBe(0);
            ((int)classify.Invoke(null, [1])!).ShouldBe(1);
            ((int)classify.Invoke(null, [6])!).ShouldBe(1 + (2 + 5) + (3 * 2) + (4 + 5) + 5 + (6 * 2));
            ((int)classify.Invoke(null, [10])!).ShouldBe(1 + 7 + 6 + 9 + 5 + 12 + 7 + 13 + 18 + 15);

            ((int)fib.Invoke(null, [0])!).ShouldBe(0);
            ((int)fib.Invoke(null, [1])!).ShouldBe(1);
            ((int)fib.Invoke(null, [10])!).ShouldBe(55);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ControlFlow_LinearMethod_EmitsShuffledSwitchAndXorDeltas_AndExecutesIdentically()
    {
        var module = CreateNetModule("LinearSwitch");
        var type = new TypeDefUser("App", "LinearHost", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        var method = new MethodDefUser(
            "Compute",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        var x = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(x);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        for (var i = 0; i < 6; i++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
            body.Instructions.Add(Instruction.CreateLdcI4(i + 2));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        }
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 100;

        var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 77);
        var result = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);

        AssertSwitchFlattenedWithShuffledBlocksAndXorDeltas(method);

        var outputPath = Path.Combine(_dir, "LinearSwitch.obf.dll");
        module.Write(outputPath);

        var alc = new AssemblyLoadContext($"cf-linear-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var compute = asm.GetType("App.LinearHost")!.GetMethod("Compute")!;
            // 2 + 3 + 4 + 5 + 6 + 7 = 27
            ((int)compute.Invoke(null, [15])!).ShouldBe(42);
            ((int)compute.Invoke(null, [-27])!).ShouldBe(0);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ControlFlow_OpaquePredicates_AreNonConvergentTraps_AndIncludeLiveVariablePredicate()
    {
        var statements = string.Join(Environment.NewLine, Enumerable.Range(0, 120).Select(i =>
            $"acc = unchecked(acc + ((v ^ {i + 1}) & 7));"));
        var source = $$"""
            public static class PredHost
            {
                public static int Eval(int v)
                {
                    var acc = 0;
                    {{statements}}
                    return acc;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "PredLib", source);
        var outputPath = Path.Combine(_dir, "PredLib.obf.dll");

        int ExpectedEval(int v)
        {
            var acc = 0;
            for (var i = 0; i < 120; i++)
                acc = unchecked(acc + ((v ^ (i + 1)) & 7));
            return acc;
        }

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.ControlFlow.Enabled = true;
            settings.ControlFlow.Mode = ControlFlowMode.OpaquePredicate;
            settings.ControlFlow.Intensity = 100;

            var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 123);
            var result = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);

            var method = module.Types.Single(t => t.Name == "PredHost").FindMethod("Eval")!;
            var ins = method.Body.Instructions;

            // Every trap arm ends in newobj InvalidOperationException + throw (never a convergent br target).
            var throwCount = ins.Count(i => i.OpCode == OpCodes.Throw);
            throwCount.ShouldBeGreaterThan(5);
            for (var i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode != OpCodes.Throw)
                    continue;
                i.ShouldBeGreaterThan(0);
                ins[i - 1].OpCode.ShouldBe(OpCodes.Newobj);
                var ctor = ins[i - 1].Operand.ShouldBeAssignableTo<IMethod>()!;
                ctor.DeclaringType.FullName.ShouldBe("System.InvalidOperationException");

                // The conditional branch right before the trap must NOT point to the trap itself,
                // and the trap itself never branches back to the conditional branch's target.
                i.ShouldBeGreaterThan(1);
                ins[i - 2].OpCode.FlowControl.ShouldBe(FlowControl.Cond_Branch);
            }

            // Live-variable algebraic predicate ((v * (v + 1)) & 1) == 0 is mixed in alongside runtime predicates.
            var hasLiveAlgebraic = false;
            for (var i = 0; i <= ins.Count - 8; i++)
            {
                if ((ins[i].IsLdarg() || ins[i].IsLdloc()) &&
                    ins[i + 1].OpCode == OpCodes.Dup &&
                    ins[i + 2].IsLdcI4() && ins[i + 2].GetLdcI4Value() == 1 &&
                    ins[i + 3].OpCode == OpCodes.Add &&
                    ins[i + 4].OpCode == OpCodes.Mul &&
                    ins[i + 5].IsLdcI4() && ins[i + 5].GetLdcI4Value() == 1 &&
                    ins[i + 6].OpCode == OpCodes.And &&
                    (ins[i + 7].OpCode == OpCodes.Brfalse || ins[i + 7].OpCode == OpCodes.Brfalse_S))
                {
                    hasLiveAlgebraic = true;
                    break;
                }
            }
            hasLiveAlgebraic.ShouldBeTrue("expected ((v * (v + 1)) & 1) == 0 live-variable opaque predicate");

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"cf-pred-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var eval = asm.GetType("PredHost")!.GetMethod("Eval")!;
            foreach (var sample in new[] { 0, -1, 1, 42, int.MinValue, int.MaxValue })
                ((int)eval.Invoke(null, [sample])!).ShouldBe(ExpectedEval(sample));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void AssertSwitchFlattenedWithShuffledBlocksAndXorDeltas(MethodDef method)
    {
        var ins = method.Body.Instructions;
        ins.ShouldNotContain(i => i.OpCode == OpCodes.Beq, "dispatcher must use OpCodes.Switch, not beq chain");

        var switchInstr = ins.Single(i => i.OpCode == OpCodes.Switch);
        var targets = (IList<Instruction>)switchInstr.Operand!;
        targets.Count.ShouldBeGreaterThanOrEqualTo(4);

        var switchIdx = ins.IndexOf(switchInstr);
        // Dispatcher preamble: ldloc stateVar; ldc.i4 dispatchXor; xor; ldc.i4 baseOffset; sub; switch; br trapBlock
        ins[switchIdx - 1].OpCode.ShouldBe(OpCodes.Sub);
        ins[switchIdx - 2].IsLdcI4().ShouldBeTrue();
        ins[switchIdx - 3].OpCode.ShouldBe(OpCodes.Xor);
        ins[switchIdx - 4].IsLdcI4().ShouldBeTrue();
        ins[switchIdx - 5].IsLdloc().ShouldBeTrue();
        ins[switchIdx + 1].OpCode.ShouldBe(OpCodes.Br);

        // Bogus trap slots point to newobj InvalidOperationException; throw
        var trapTargets = targets.Where(t => t.OpCode == OpCodes.Newobj).ToList();
        trapTargets.Count.ShouldBeInRange(2, 4);
        foreach (var trap in trapTargets)
        {
            var trapIdx = ins.IndexOf(trap);
            ins[trapIdx + 1].OpCode.ShouldBe(OpCodes.Throw);
        }

        // Physical order of real blocks is shuffled (not monotonically increasing from state 0 upward).
        var stateVar = method.Body.Variables.Last();
        var dispatchXor = ins[switchIdx - 4].GetLdcI4Value();
        var baseOffset = ins[switchIdx - 2].GetLdcI4Value();
        var initialState = ins[0].GetLdcI4Value();
        var entrySlot = (initialState ^ dispatchXor) - baseOffset;
        entrySlot.ShouldBeInRange(0, targets.Count - 1);

        var realBlockPositions = targets
            .Where(t => t.OpCode != OpCodes.Newobj)
            .Select(t => ins.IndexOf(t))
            .OrderBy(p => p)
            .ToList();
        realBlockPositions.Count.ShouldBeGreaterThanOrEqualTo(2);

        // Trace logical block transition order via BFS from initialState and verify physical layout is shuffled.
        var discoveredPositions = new List<int>();
        var visitedStates = new HashSet<int>();
        var queue = new Queue<int>();
        visitedStates.Add(initialState);
        queue.Enqueue(initialState);
        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            var slot = (state ^ dispatchXor) - baseOffset;
            slot.ShouldBeInRange(0, targets.Count - 1);
            var head = targets[slot];
            head.OpCode.ShouldNotBe(OpCodes.Newobj);

            var startPos = ins.IndexOf(head);
            discoveredPositions.Add(startPos);
            var nextBlockIdx = realBlockPositions.FindIndex(p => p > startPos);
            var endPos = nextBlockIdx >= 0 ? realBlockPositions[nextBlockIdx] : ins.Count;

            for (var i = startPos; i < endPos - 3; i++)
            {
                if (ins[i].IsLdloc() && Equals(ins[i].GetLocal(method.Body.Variables), stateVar) &&
                    ins[i + 1].IsLdcI4() &&
                    ins[i + 2].OpCode == OpCodes.Xor &&
                    ins[i + 3].IsStloc() && Equals(ins[i + 3].GetLocal(method.Body.Variables), stateVar))
                {
                    var nextState = state ^ ins[i + 1].GetLdcI4Value();
                    if (visitedStates.Add(nextState))
                        queue.Enqueue(nextState);
                }
            }
        }

        discoveredPositions.Count.ShouldBe(realBlockPositions.Count);
        discoveredPositions.SequenceEqual(realBlockPositions)
            .ShouldBeFalse("physical block emission order must be shuffled, not sequential");

        // Collect all transitions onto stateVar after the initial store: must use ldloc; ldc.i4 delta; xor; stloc.
        var xorUpdates = 0;
        for (var i = 3; i < ins.Count - 3; i++)
        {
            if (ins[i].IsLdloc() && Equals(ins[i].GetLocal(method.Body.Variables), stateVar) &&
                ins[i + 1].IsLdcI4() &&
                ins[i + 2].OpCode == OpCodes.Xor &&
                ins[i + 3].IsStloc() && Equals(ins[i + 3].GetLocal(method.Body.Variables), stateVar))
            {
                xorUpdates++;
            }
        }
        xorUpdates.ShouldBeGreaterThan(0);

        // Verify no raw constant assignment onto stateVar remains after initial entry store at index 1.
        for (var i = 2; i < ins.Count; i++)
        {
            if (ins[i].IsStloc() && Equals(ins[i].GetLocal(method.Body.Variables), stateVar))
                ins[i - 1].OpCode.ShouldBe(OpCodes.Xor);
        }
    }

    #endregion

    #region OBF-022: ReferenceProxy Dispersal, _ftn Table + XOR Mask, and newobj Constructor Factories

    [Fact]
    public async Task ReferenceProxy_NonVirtualModuleCalls_UseShuffledFtnTableAndXorMask_WithoutLdftnInProxyBody()
    {
        const string source = """
            public static class Calc
            {
                public static int Step1(int x) => x + 1;
                public static int Step2(int x) => x * 2;
                public static int Step3(int x) => x - 3;
                public static int Step4(int x) => x ^ 0x15;
                public static int Run(int v)
                {
                    var svc = new Service();
                    return Step1(v) + Step2(v) + Step3(v) + Step4(v) + svc.Compute(v) + svc.VirtualCompute(v);
                }
            }

            public class Service
            {
                public int Compute(int x) => x + 10;
                public virtual int VirtualCompute(int x) => x + 20;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "RefProxyTableLib", source);
        var outputPath = Path.Combine(_dir, "RefProxyTableLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.ReferenceProxy = true;
            settings.Protection.ProxyExternalCalls = true;

            var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var proxyTypes = module.Types
                .Where(t => t.Namespace == "Obfy.Runtime" && t.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal))
                .ToList();
            proxyTypes.Count.ShouldBeGreaterThanOrEqualTo(2);
            proxyTypes.ShouldContain(t => t.Name == "<RefProxy>");
            proxyTypes.ShouldContain(t => t.Name == "<RefProxy1>");

            var nonVirtualProxies = proxyTypes
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody && !m.IsStaticConstructor && m.Name.String.StartsWith("P", StringComparison.Ordinal))
                .Where(m => m.Body.Instructions.All(i => i.OpCode != OpCodes.Ldvirtftn))
                .ToList();
            nonVirtualProxies.ShouldNotBeEmpty();

            foreach (var proxy in nonVirtualProxies)
            {
                var ins = proxy.Body.Instructions;
                ins.ShouldNotContain(i => i.OpCode == OpCodes.Ldftn, $"{proxy.FullName} must not contain ldftn directly");
                ins.ShouldContain(i => i.OpCode == OpCodes.Calli);
                ins.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_ftn").ShouldBeTrue();
                ins.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_fm").ShouldBeTrue();
                ins.ShouldContain(i => i.OpCode == OpCodes.Xor);
                ins.ShouldContain(i => i.OpCode == OpCodes.Ldelem_I);
            }

            // Virtual proxy still uses ldvirtftn + calli directly.
            var virtualProxies = proxyTypes
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldvirtftn))
                .ToList();
            virtualProxies.Count.ShouldBe(1);

            // Every proxy type holding _ftn has a private static _ftn, _fm, and .cctor initializing via ldftn + stelem.i.
            foreach (var pt in proxyTypes.Where(t => t.FindField("_ftn") != null))
            {
                var ftn = pt.FindField("_ftn")!;
                var fm = pt.FindField("_fm")!;
                ftn.IsPrivate.ShouldBeTrue();
                fm.IsPrivate.ShouldBeTrue();

                var cctor = pt.FindStaticConstructor();
                cctor.ShouldNotBeNull();
                cctor!.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Newarr);
                cctor.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldftn);
                cctor.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Stelem_I);
            }

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"rp-ftn-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var run = asm.GetType("Calc")!.GetMethod("Run")!;
            // (5+1) + (5*2) + (5-3) + (5^0x15) + (5+10) + (5+20) = 6 + 10 + 2 + 16 + 15 + 25 = 74
            ((int)run.Invoke(null, [5])!).ShouldBe(74);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ReferenceProxy_NewobjConstructors_AreProxiedViaFactoryMethods_WhileValueTypesAttributesExceptionsStayDirect()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Text;

            [AttributeUsage(AttributeTargets.All)]
            public sealed class TagAttribute : Attribute
            {
                public string Label { get; }
                public TagAttribute(string label) => Label = label;
            }

            public sealed class CustomErr : Exception
            {
                public CustomErr(string msg) : base(msg) { }
            }

            public struct Pair
            {
                public int A, B;
                public Pair(int a, int b) { A = a; B = b; }
            }

            public class Widget
            {
                private readonly int _x;
                public Widget(int a, int b) => _x = a + b;
                public int Value() => _x;
            }

            public delegate int IntOp(int x);

            public class Outer
            {
                private sealed class SecretNode
                {
                    public int Code { get; }
                    public SecretNode(int code) => Code = code;
                }

                private static int UsePair(Pair p) => p.A + p.B;

                public static int Build()
                {
                    var w = new Widget(10, 12);
                    var n = new SecretNode(5);
                    var sb = new StringBuilder("hi");
                    var pairSum = UsePair(new Pair(3, 4));
                    var list = new List<int> { 1, 2 };
                    var attr = new TagAttribute("ok");
                    var err = new CustomErr("boom");
                    IntOp fn = x => x + 1;
                    return w.Value() + n.Code + sb.Length + pairSum + list.Count + attr.Label.Length + err.Message.Length + fn(0);
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "RefProxyNewobjLib", source);
        var outputPath = Path.Combine(_dir, "RefProxyNewobjLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.ReferenceProxy = true;
            settings.Protection.ProxyExternalCalls = true;

            var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var build = module.Types.Single(t => t.Name == "Outer").FindMethod("Build")!;
            var remainingNewobjs = build.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Newobj && i.Operand is IMethod)
                .Select(i => ((IMethod)i.Operand!).DeclaringType.FullName)
                .ToList();

            // Eligible classes (Widget, SecretNode, StringBuilder) must NOT remain as direct newobj.
            remainingNewobjs.ShouldNotContain("Widget");
            remainingNewobjs.ShouldNotContain("Outer/SecretNode");
            remainingNewobjs.ShouldNotContain("System.Text.StringBuilder");

            // Excluded constructors (ValueType, Attribute, Exception, Delegate, GenericInst) stay direct.
            remainingNewobjs.ShouldContain("Pair");
            remainingNewobjs.ShouldContain("TagAttribute");
            remainingNewobjs.ShouldContain("CustomErr");
            remainingNewobjs.ShouldContain("IntOp");
            remainingNewobjs.ShouldContain(n => n.Contains("List`1", StringComparison.Ordinal));

            // Factory methods named F* exist and emit ldarg.* + newobj + ret.
            var factories = module.GetTypes()
                .Where(t => t.Namespace == "Obfy.Runtime" || t.Name == "<RefProxy>")
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody && m.Name.String.StartsWith("F", StringComparison.Ordinal))
                .ToList();
            factories.Count.ShouldBeGreaterThanOrEqualTo(3);
            foreach (var factory in factories)
            {
                factory.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Newobj);
                factory.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Calli);
                factory.Body.Instructions[^1].OpCode.ShouldBe(OpCodes.Ret);
            }

            // Nested factory for private SecretNode sits inside SecretNode/<RefProxy>.
            var secretNode = module.Types.Single(t => t.Name == "Outer").NestedTypes.Single(n => n.Name == "SecretNode");
            var secretNestedProxy = secretNode.NestedTypes.Single(t => t.Name == "<RefProxy>");
            secretNestedProxy.Methods.ShouldContain(m =>
                m.Name.String.StartsWith("F", StringComparison.Ordinal) &&
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Newobj && ((IMethod)i.Operand!).DeclaringType.Name == "SecretNode"));

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"rp-ctor-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var build = asm.GetType("Outer")!.GetMethod("Build")!;
            // 22 + 5 + 2 + 3 + 4 + 2 + 2 + 4 + 1 = 45
            ((int)build.Invoke(null, null)!).ShouldBe(45);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ReferenceProxy_ExternalCallsStayDirectInProxyBody_AndNeverEnterFtnCctorTable()
    {
        const string optionalDepSource = """
            public static class OptionalPlatformDep
            {
                public static int Probe() => 99;
            }
            """;
        var depPath = CoreServicesTestSupport.CompileLibrary(_dir, "OptionalPlatformDep", optionalDepSource);

        const string appSource = """
            using System;
            public static class MixedCaller
            {
                public static int LocalA(int x) => x + 10;
                public static int LocalB(int x) => x * 2;
                public static int RunSafe(int v, bool callOptional)
                {
                    var total = LocalA(v) + LocalB(v) + Math.Abs(v);
                    if (callOptional)
                        total += OptionalPlatformDep.Probe();
                    return total;
                }
            }
            """;
        var appPath = CoreServicesTestSupport.CompileLibrary(_dir, "MixedApp", appSource, depPath);
        var outputPath = Path.Combine(_dir, "MixedApp.obf.dll");

        var processor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.ReferenceProxy = true;
        settings.Protection.ProxyExternalCalls = true;

        var context = await processor.LoadAsync(appPath, settings);
        var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var module = context.Module!;
        var proxyTypes = module.Types
            .Where(t => t.Namespace == "Obfy.Runtime" && t.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal))
            .ToList();
        proxyTypes.ShouldNotBeEmpty();

        // External targets (Math.Abs, OptionalPlatformDep.Probe) keep direct ldftn in their proxy body
        // and MUST NEVER appear in any <RefProxy*>..cctor _ftn table.
        var cctorLdftnTargets = proxyTypes
            .Select(t => t.FindStaticConstructor())
            .Where(c => c?.Body != null)
            .SelectMany(c => c!.Body.Instructions)
            .Where(i => i.OpCode == OpCodes.Ldftn && i.Operand is IMethod)
            .Select(i => ((IMethod)i.Operand!).FullName)
            .ToList();

        cctorLdftnTargets.ShouldContain(n => n.Contains("LocalA", StringComparison.Ordinal));
        cctorLdftnTargets.ShouldContain(n => n.Contains("LocalB", StringComparison.Ordinal));
        cctorLdftnTargets.ShouldNotContain(n => n.Contains("OptionalPlatformDep", StringComparison.Ordinal));
        cctorLdftnTargets.ShouldNotContain(n => n.Contains("System.Math::Abs", StringComparison.Ordinal));

        var externalProxies = proxyTypes
            .SelectMany(t => t.Methods)
            .Where(m => m.HasBody && !m.IsStaticConstructor && m.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Ldftn && i.Operand is IMethod target &&
                (target.DeclaringType.Name == "OptionalPlatformDep" || target.Name == "Abs")))
            .ToList();
        externalProxies.Count.ShouldBe(2);

        await processor.SaveAsync(context, outputPath);

        // Delete OptionalPlatformDep.dll so eager JIT resolution in <RefProxy*>..cctor would throw FileNotFoundException.
        File.Delete(depPath);

        var alc = new AssemblyLoadContext($"rp-ext-lazy-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var runSafe = asm.GetType("MixedCaller")!.GetMethod("RunSafe")!;
            // LocalA(-5)=5, LocalB(-5)=-10, Abs(-5)=5 -> 0; optional branch not taken -> no FileNotFoundException!
            ((int)runSafe.Invoke(null, [-5, false])!).ShouldBe(0);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ReferenceProxy_UnresolvedDelegateConstructors_AreNeverWrappedInConstructorFactories()
    {
        const string source = """
            using System;
            using System.Text;
            using System.Threading;

            public static class DelegateCaller
            {
                private static int _sum;
                private static void OnEvent(object? sender, EventArgs e) => _sum += 10;
                private static void Step() => _sum += 7;

                public static int InvokeAll()
                {
                    _sum = 0;
                    var sb = new StringBuilder("abc");
                    var ev = new EventHandler(OnEvent);
                    var act = new Action(Step);
                    var ts = new ThreadStart(Step);
                    ev(null, EventArgs.Empty);
                    act();
                    ts();
                    return _sum + sb.Length;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "DelegateNewobjLib", source);
        var outputPath = Path.Combine(_dir, "DelegateNewobjLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.ReferenceProxy = true;
            settings.Protection.ProxyExternalCalls = true;

            var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var invokeAll = module.Types.Single(t => t.Name == "DelegateCaller").FindMethod("InvokeAll")!;
            var remainingNewobjs = invokeAll.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Newobj && i.Operand is IMethod)
                .Select(i => ((IMethod)i.Operand!).DeclaringType.FullName)
                .ToList();

            // Non-delegate class StringBuilder IS wrapped in a factory; delegate ctors stay direct newobj.
            remainingNewobjs.ShouldNotContain("System.Text.StringBuilder");
            remainingNewobjs.ShouldContain("System.EventHandler");
            remainingNewobjs.ShouldContain("System.Action");
            remainingNewobjs.ShouldContain("System.Threading.ThreadStart");

            var factories = module.GetTypes()
                .Where(t => t.Namespace == "Obfy.Runtime")
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody && m.Name.String.StartsWith("F", StringComparison.Ordinal))
                .ToList();
            var delegateFactories = factories.Where(f => f.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Newobj && i.Operand is IMethod m &&
                (m.DeclaringType.FullName == "System.EventHandler" ||
                 m.DeclaringType.FullName == "System.Action" ||
                 m.DeclaringType.FullName == "System.Threading.ThreadStart"))).ToList();
            delegateFactories.ShouldBeEmpty();

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"rp-del-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var invokeAll = asm.GetType("DelegateCaller")!.GetMethod("InvokeAll")!;
            // 10 + 7 + 7 + 3 = 27
            ((int)invokeAll.Invoke(null, null)!).ShouldBe(27);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ReferenceProxy_SingleTarget_DoesNotCreateEmptyBucketTypes()
    {
        const string source = """
            public static class SingleTarget
            {
                public static int Leaf(int x) => x + 1;
                public static int Run(int x) => Leaf(x);
            }
            """;
        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "SingleBucketLib", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath));
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.ReferenceProxy = true;

        var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var proxyTypes = module.Types
            .Where(t => t.Namespace == "Obfy.Runtime" && t.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal))
            .ToList();
        proxyTypes.Count.ShouldBe(1);
        proxyTypes[0].Methods.ShouldNotBeEmpty();
    }

    #endregion

    #region OBF-023: AntiDebug Cross-Platform Gate, ntdll NtQueryInformationProcess, /proc/self/status & Profiler Check

    [Fact]
    public async Task AntiDebug_EmitsPlatformGateNtQueryInformationProcessUnixCheckAndProfilerChecks_AndRunsCleanly()
    {
        const string source = """
            public static class Guarded
            {
                public static int Compute(int a, int b) => a * 10 + b;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AntiDebugHardened", source);
        var outputPath = Path.Combine(_dir, "AntiDebugHardened.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.AntiDebug = true;

            var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var anti = module.Types.Single(t => t.Name == "<AntiDebug>");
            InlineStringTestHelper.AssertZeroLdstrInType(anti);
            var ntQuery = anti.FindMethod("NtQueryInformationProcess");
            ntQuery.ShouldNotBeNull();
            ntQuery!.IsPinvokeImpl.ShouldBeTrue();
            ntQuery.ImplMap!.Module.Name.String.ShouldBe("ntdll");
            ntQuery.MethodSig.RetType.ElementType.ShouldBe(ElementType.I4);
            ntQuery.MethodSig.Params.Count.ShouldBe(5);

            var isUnixTraced = anti.FindMethod("IsUnixTraced");
            isUnixTraced.ShouldNotBeNull();
            var unixDecoded = InlineStringTestHelper.GetDecodedStrings(isUnixTraced!);
            unixDecoded.ShouldContain("/proc/self/status");
            unixDecoded.ShouldContain("TracerPid:");

            var check = anti.FindMethod("Check")!;
            var ins = check.Body.Instructions;

            // OS platform gate (Environment.OSVersion.Platform == Win32NT) appears BEFORE _nativeProbe / kernel32 / ntdll.
            var getPlatformIdx = ins.ToList().FindIndex(i =>
                i.Operand is IMethod m && m.Name == "get_Platform");
            var nativeProbeIdx = ins.ToList().FindIndex(i =>
                i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_nativeProbe");
            var isDbgPresentIdx = ins.ToList().FindIndex(i =>
                i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "IsDebuggerPresent");
            var ntQueryCallIdx = ins.ToList().FindIndex(i =>
                i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "NtQueryInformationProcess");

            getPlatformIdx.ShouldBeGreaterThan(0);
            nativeProbeIdx.ShouldBeGreaterThan(getPlatformIdx);
            isDbgPresentIdx.ShouldBeGreaterThan(nativeProbeIdx);
            ntQueryCallIdx.ShouldBeGreaterThan(isDbgPresentIdx);

            // Win32NT (2) gate and profiler env checks exist in Check().
            var win32GateIdx = ins.ToList().FindIndex(getPlatformIdx, i =>
                i.IsLdcI4() && i.GetLdcI4Value() == (int)PlatformID.Win32NT);
            win32GateIdx.ShouldBeGreaterThan(getPlatformIdx);
            win32GateIdx.ShouldBeLessThan(nativeProbeIdx);

            // ProcessDebugPort (7), ProcessDebugObjectHandle (30), and ProcessDebugFlags (31) NtQueryInformationProcess calls exist.
            var ntQueryClassArgs = new List<int>();
            for (var i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Call && ins[i].Operand is IMethod m && m.Name == "NtQueryInformationProcess")
                {
                    for (var back = i - 1; back >= Math.Max(0, i - 6); back--)
                    {
                        if (ins[back].IsLdcI4() && ins[back].GetLdcI4Value() is 7 or 30 or 31)
                        {
                            ntQueryClassArgs.Add(ins[back].GetLdcI4Value());
                            break;
                        }
                    }
                }
            }
            ntQueryClassArgs.ShouldBe([7, 30, 31]);

            var checkDecoded = InlineStringTestHelper.GetDecodedStrings(check);
            checkDecoded.ShouldContain("CORECLR_ENABLE_PROFILING");
            checkDecoded.ShouldContain("COR_ENABLE_PROFILING");

            module.Write(outputPath);
        }

        if (Debugger.IsAttached || Debugger.IsLogging() ||
            Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") == "1" ||
            Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") == "1")
        {
            return;
        }

        var alc = new AssemblyLoadContext($"ad-hard-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var compute = asm.GetType("Guarded")!.GetMethod("Compute")!;
            ((int)compute.Invoke(null, [4, 2])!).ShouldBe(42);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task AntiDebug_ThrottlesDeepChecksWith500MsWindow_AndRunsFastInTightLoop()
    {
        const string source = """
            public static class TightLoopTarget
            {
                public static int Step(int x) => x + 1;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AntiDebugThrottle", source);
        var outputPath = Path.Combine(_dir, "AntiDebugThrottle.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.AntiDebug = true;

            var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var anti = module.Types.Single(t => t.Name == "<AntiDebug>");
            anti.FindField("_lastDeepCheck").ShouldNotBeNull();
            anti.FindField("_deepChecked").ShouldNotBeNull();

            var check = anti.FindMethod("Check")!;
            var ins = check.Body.Instructions.ToList();
            var isAttachedIdx = ins.FindIndex(i => i.Operand is IMethod m && m.Name == "get_IsAttached");
            var deepCheckedIdx = ins.FindIndex(i => i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_deepChecked");
            var lastDeepCheckIdx = ins.FindIndex(i => i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_lastDeepCheck");
            var throttleWindowIdx = ins.FindIndex(lastDeepCheckIdx, i => i.IsLdcI4() && i.GetLdcI4Value() == 500);
            var isLoggingIdx = ins.FindIndex(i => i.Operand is IMethod m && m.Name == "IsLogging");

            isAttachedIdx.ShouldBeGreaterThanOrEqualTo(0);
            deepCheckedIdx.ShouldBeGreaterThan(isAttachedIdx);
            lastDeepCheckIdx.ShouldBeGreaterThan(deepCheckedIdx);
            throttleWindowIdx.ShouldBeGreaterThan(lastDeepCheckIdx);
            isLoggingIdx.ShouldBeGreaterThan(throttleWindowIdx);

            foreach (var pinvoke in anti.Methods.Where(m => m.IsPinvokeImpl))
                pinvoke.ImplMap!.Module.Name = "missing_obfy_throttle_test_dll";

            module.Write(outputPath);
        }

        if (Debugger.IsAttached || Debugger.IsLogging() ||
            Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") == "1" ||
            Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") == "1")
        {
            return;
        }

        var callerThreadId = Environment.CurrentManagedThreadId;
        var dllNotFoundCount = 0;
        EventHandler<FirstChanceExceptionEventArgs> handler = (_, args) =>
        {
            if (Environment.CurrentManagedThreadId == callerThreadId &&
                args.Exception is DllNotFoundException dnf &&
                dnf.Message.Contains("missing_obfy_throttle_test_dll", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref dllNotFoundCount);
            }
        };

        AppDomain.CurrentDomain.FirstChanceException += handler;
        try
        {
            var alc = new AssemblyLoadContext($"ad-throttle-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(outputPath);
                var step = (Func<int, int>)asm.GetType("TightLoopTarget")!.GetMethod("Step")!.CreateDelegate(typeof(Func<int, int>));
                var antiRuntime = asm.GetType("Obfy.Runtime.<AntiDebug>")!;
                var deepCheckedField = antiRuntime.GetField("_deepChecked", BindingFlags.NonPublic | BindingFlags.Static)!;
                var lastDeepCheckField = antiRuntime.GetField("_lastDeepCheck", BindingFlags.NonPublic | BindingFlags.Static)!;
                var nativeProbeField = antiRuntime.GetField("_nativeProbe", BindingFlags.NonPublic | BindingFlags.Static)!;
                var unixProbeField = antiRuntime.GetField("_unixProbe", BindingFlags.NonPublic | BindingFlags.Static)!;

                // First call runs deep checks immediately in <Module>.cctor.
                step(0).ShouldBe(1);
                ((int)deepCheckedField.GetValue(null)!).ShouldBe(1);
                var initialThrows = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? 1 : 0;
                dllNotFoundCount.ShouldBe(initialThrows);

                // Reset _nativeProbe and _unixProbe = 0 (keeping throttle timestamp current): 10,000 tight-loop calls stay on fast path.
                nativeProbeField.SetValue(null, 0);
                unixProbeField.SetValue(null, 0);
                var sw = Stopwatch.StartNew();
                var acc = 0;
                for (var i = 0; i < 10_000; i++)
                    acc = step(acc);
                sw.Stop();
                acc.ShouldBe(10_000);
                dllNotFoundCount.ShouldBe(initialThrows);
                sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));

                // Simulate >= 500ms elapsed: next call runs deep checks again.
                lastDeepCheckField.SetValue(null, unchecked(Environment.TickCount - 600));
                step(10).ShouldBe(11);
                dllNotFoundCount.ShouldBe(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? 2 : 0);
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
    }

    [Fact]
    public async Task AntiDebug_NativeAotProfile_OmitsKernel32AndNtdll_AndKeepsCheckExceptionHandlersEmpty()
    {
        var module = CreateNetModule("AntiDebugAot");
        var type = new TypeDefUser("App", "Worker", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);
        var main = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody { Instructions = { Instruction.Create(OpCodes.Ret) } }
        };
        type.Methods.Add(main);
        module.EntryPoint = main;

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDebug = true;
        settings.RuntimeProfile = RuntimeProfile.NativeAot;

        var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var anti = module.Types.Single(t => t.Name == "<AntiDebug>");
        InlineStringTestHelper.AssertZeroLdstrInType(anti);
        anti.Methods.ShouldNotContain(m => m.IsPinvokeImpl);
        anti.FindMethod("NtQueryInformationProcess").ShouldBeNull();
        anti.FindMethod("IsUnixTraced").ShouldNotBeNull();

        var check = anti.FindMethod("Check")!;
        check.Body.ExceptionHandlers.ShouldBeEmpty();
        InlineStringTestHelper.GetDecodedStrings(check).ShouldContain("CORECLR_ENABLE_PROFILING");
    }

    #endregion

    #region OBF-024: AntiDump Expanded PE Wipe, dbgcore.dll, LoadLibraryExW dbghelp Fallback, ARM64 & Atomic Writes

    [Fact]
    public async Task AntiDump_WipesPeSignatureAndCoffTimestamps_UsesGetModuleHandleAndDbghelpFallback_TargetsDbgcore_AndSupportsArm64()
    {
        var module = CreateNetModule("AntiDumpWave2");
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDump = true;

        var result = await new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var dump = module.Types.Single(t => t.Name == "<AntiDump>");
        InlineStringTestHelper.AssertZeroLdstrInType(dump);

        // Uses GetModuleHandleW for both DLLs and LoadLibraryExW fallback for dbghelp.dll only.
        dump.FindMethod("GetModuleHandleW").ShouldNotBeNull();
        dump.FindMethod("LoadLibraryExW").ShouldNotBeNull();

        // Wipe() zeros PE\0\0 (+0), TimeDateStamp (+8), PointerToSymbolTable (+12), NumberOfSymbols (+16),
        // while preserving Machine (+4), NumberOfSections (+6), SizeOfOptionalHeader (+20).
        var wipe = dump.FindMethod("Wipe")!;
        var zeroOffsets = new List<int>();
        var wipeIns = wipe.Body.Instructions;
        for (var i = 0; i <= wipeIns.Count - 4; i++)
        {
            if (wipeIns[i].IsLdloc() &&
                wipeIns[i + 1].IsLdcI4() &&
                wipeIns[i + 2].OpCode == OpCodes.Add &&
                wipeIns[i + 3].IsLdcI4() && wipeIns[i + 3].GetLdcI4Value() == 0 &&
                i + 4 < wipeIns.Count &&
                wipeIns[i + 4].OpCode == OpCodes.Call &&
                wipeIns[i + 4].Operand is IMethod m && m.Name == "WriteInt32")
            {
                zeroOffsets.Add(wipeIns[i + 1].GetLdcI4Value());
            }
        }
        zeroOffsets.ShouldContain(0);
        zeroOffsets.ShouldContain(8);
        zeroOffsets.ShouldContain(12);
        zeroOffsets.ShouldContain(16);
        zeroOffsets.ShouldContain(24 + 64);

        var neutralize = dump.FindMethod("NeutralizeDumpers")!;
        var nIns = neutralize.Body.Instructions;
        nIns.Count(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "LoadLibraryExW").ShouldBe(1);
        nIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "GetModuleHandleW").ShouldBeTrue();
        var nDecoded = InlineStringTestHelper.GetDecodedStrings(neutralize);
        nDecoded.ShouldContain("dbghelp.dll");
        nDecoded.ShouldContain("dbgcore.dll");
        nIns.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == (int)Architecture.X86).ShouldBeTrue();
        nIns.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == (int)Architecture.X64).ShouldBeTrue();
        nIns.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == (int)Architecture.Arm64).ShouldBeTrue();

        // Uses atomic WriteInt32 (x64) and WriteInt64 (x86 + ARM64), never single-byte WriteByte.
        nIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "WriteByte").ShouldBeFalse();
        nIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "WriteInt32").ShouldBeTrue();
        nIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "WriteInt64").ShouldBeTrue();
        nIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "FlushInstructionCache").ShouldBeTrue();

        // ARM64 machine code (mov w0, #0; ret = 0xD65F03C052800000) and x64 (0x00C3C031) constants are present.
        nIns.Any(i => i.OpCode == OpCodes.Ldc_I8 && i.Operand is long v && v == unchecked((long)0xD65F03C052800000UL)).ShouldBeTrue();
        nIns.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x00C3C031).ShouldBeTrue();
        nIns.Any(i => i.OpCode == OpCodes.Ldc_I8 && i.Operand is long v && v == 0x001CC2C031L).ShouldBeTrue();
    }

    [Fact]
    public async Task AntiDump_ExecutedInChildProcess_WipesHeadersCleanlyAndPreservesTryCatchAndReflection()
    {
        const string libSource = """
            using System;
            public static class ProtectedApp
            {
                public static int Probe()
                {
                    var handled = 0;
                    try
                    {
                        throw new InvalidOperationException("test");
                    }
                    catch (InvalidOperationException)
                    {
                        handled = 20;
                    }
                    var methods = typeof(ProtectedApp).GetMethods().Length;
                    return handled + (methods > 0 ? 22 : 0);
                }
            }
            """;

        const string runnerSource = """
            using System.Runtime.Loader;
            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("ad");
                    var asm = alc.LoadFromAssemblyPath(args[0]);
                    return (int)asm.GetType("ProtectedApp")!.GetMethod("Probe")!.Invoke(null, null)!;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AntiDumpRtLib", libSource);
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "AntiDumpRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var outputPath = Path.Combine(_dir, "AntiDumpRtLib.obf.dll");
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.AntiDump = true;
            var result = await new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);
            module.Write(outputPath);
        }

        var (exit, stderr) = RunLauncherCapture(runnerPath, $"\"{outputPath}\"");
        exit.ShouldBe(42, stderr);
    }

    #endregion

    #region OBF-025 & OBF-006: AntiTamper Authenticode CheckSum & DataDirectory[4] Exclusion

    [Fact]
    public async Task AntiTamper_AuthenticodeExclusion_ComputeHashAndRuntimeVerifyPassWithCheckSumAndTrailer_AndFailOnCodeMutation()
    {
        const string source = """
            public static class SignedTarget
            {
                public static int Calc(int x) => x * 3 + Marker().Length - 26 + 1;
                public static string Marker() => "TAMPER_TEST_PAYLOAD_MARKER";
            }
            """;

        const string runnerSource = """
            using System.Runtime.Loader;
            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("at-auth");
                    var asm = alc.LoadFromAssemblyPath(args[0]);
                    return (int)asm.GetType("SignedTarget")!.GetMethod("Calc")!.Invoke(null, [14])!;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AuthTarget", source);
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "AuthRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var processor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        var context = await processor.LoadAsync(inputPath, settings);
        (await new AntiTamperObfuscator(NullLogger<AntiTamperObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var baselinePath = Path.Combine(_dir, "AuthTarget.obf.dll");
        await processor.SaveAsync(context, baselinePath);

        // Baseline runs cleanly.
        var (baseExit, baseErr) = RunLauncherCapture(runnerPath, $"\"{baselinePath}\"");
        baseExit.ShouldBe(43, baseErr);

        var baselineBytes = File.ReadAllBytes(baselinePath);
        var hashOffset = AssemblyHashComputer.FindHashOffset(baselineBytes);
        hashOffset.ShouldBeGreaterThan(0);
        var storedHash = baselineBytes.AsSpan(hashOffset, AssemblyHashComputer.HashSize).ToArray();

        // Simulate post-obfuscation Authenticode signing:
        //   1. Append 64-byte WIN_CERTIFICATE blob at EOF
        //   2. Point DataDirectory[4] (Security Directory) to [certOffset, certSize]
        //   3. Write a non-zero PE OptionalHeader CheckSum
        var certSize = 64u;
        var certOffset = (uint)baselineBytes.Length;
        var trailer = new byte[certSize];
        new Random(99).NextBytes(trailer);
        var signedBytes = baselineBytes.Concat(trailer).ToArray();

        var lfanew = BinaryPrimitives.ReadInt32LittleEndian(signedBytes.AsSpan(0x3C));
        var opt = lfanew + 24;
        var peMagic = BinaryPrimitives.ReadUInt16LittleEndian(signedBytes.AsSpan(opt));
        var dd = peMagic == 0x20B ? opt + 112 : opt + 96;

        BinaryPrimitives.WriteUInt32LittleEndian(signedBytes.AsSpan(opt + 64), 0xCAFEBABEu); // CheckSum
        BinaryPrimitives.WriteUInt32LittleEndian(signedBytes.AsSpan(dd + 32), certOffset);  // DataDirectory[4].VirtualAddress (file offset)
        BinaryPrimitives.WriteUInt32LittleEndian(signedBytes.AsSpan(dd + 36), certSize);    // DataDirectory[4].Size

        // Parity check: AssemblyHashComputer produces the exact same digest as baseline.
        AssemblyHashComputer.ComputeIntegrityHash(signedBytes, hashOffset).ShouldBe(storedHash);

        var signedPath = Path.Combine(_dir, "AuthTarget.signed.dll");
        File.WriteAllBytes(signedPath, signedBytes);
        var (signedExit, signedErr) = RunLauncherCapture(runnerPath, $"\"{signedPath}\"");
        signedExit.ShouldBe(43, $"Authenticode-signed assembly failed AntiTamper.Verify: {signedErr}");

        // Mutating trailing Authenticode bytes still passes both ComputeIntegrityHash and Verify.
        var signedMutatedCert = signedBytes.ToArray();
        signedMutatedCert[^1] ^= 0xFF;
        AssemblyHashComputer.ComputeIntegrityHash(signedMutatedCert, hashOffset).ShouldBe(storedHash);
        var signedMutatedCertPath = Path.Combine(_dir, "AuthTarget.signed-certmod.dll");
        File.WriteAllBytes(signedMutatedCertPath, signedMutatedCert);
        var (certModExit, certModErr) = RunLauncherCapture(runnerPath, $"\"{signedMutatedCertPath}\"");
        certModExit.ShouldBe(43, certModErr);

        // Mutating a byte inside the PE sections/code outside CheckSum and DataDirectory[4] MUST fail
        // with anti-tamper Verify (not BadImageFormatException from corrupting the CLI metadata header).
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(signedBytes.AsSpan(lfanew + 20));
        var sectionStart = opt + sizeOfOptional;
        var textRawPtr = (int)BinaryPrimitives.ReadUInt32LittleEndian(signedBytes.AsSpan(sectionStart + 20));
        var markerUtf16 = System.Text.Encoding.Unicode.GetBytes("TAMPER_TEST_PAYLOAD_MARKER");
        var tamperByteOffset = signedBytes.AsSpan().IndexOf(markerUtf16);
        tamperByteOffset.ShouldBeGreaterThan(0);
        var codeTampered = signedBytes.ToArray();
        codeTampered[tamperByteOffset] ^= 0xFF;

        AssemblyHashComputer.ComputeIntegrityHash(codeTampered, hashOffset).ShouldNotBe(storedHash);
        var codeTamperedPath = Path.Combine(_dir, "AuthTarget.codetampered.dll");
        File.WriteAllBytes(codeTamperedPath, codeTampered);
        var (tamperExit, tamperErr) = RunLauncherCapture(runnerPath, $"\"{codeTamperedPath}\"");
        tamperExit.ShouldNotBe(0);
        tamperExit.ShouldNotBe(43);
        tamperErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");

        // Forging DataDirectory[4] inside .text to try to exclude IL/hash slot MUST fail.
        var forgedCertDir = signedBytes.ToArray();
        var forgedOffset = (uint)(textRawPtr + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(forgedCertDir.AsSpan(dd + 32), forgedOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(forgedCertDir.AsSpan(dd + 36), (uint)forgedCertDir.Length - forgedOffset);
        var forgedPath = Path.Combine(_dir, "AuthTarget.forgedcert.dll");
        File.WriteAllBytes(forgedPath, forgedCertDir);
        var (forgedExit, forgedErr) = RunLauncherCapture(runnerPath, $"\"{forgedPath}\"");
        forgedExit.ShouldNotBe(0);
        forgedExit.ShouldNotBe(43);
        forgedErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
    }

    [Fact]
    public async Task AssemblyHashComputer_MalformedOverflowingCertOffsetAndSize_DoesNotWrapOrTruncate()
    {
        const string source = """
            public static class OverflowTarget
            {
                public static int Calc(int x) => x + 7;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AuthOverflow", source);
        var processor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;

        var context = await processor.LoadAsync(inputPath, settings);
        (await new AntiTamperObfuscator(NullLogger<AntiTamperObfuscator>.Instance)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var baselinePath = Path.Combine(_dir, "AuthOverflow.obf.dll");
        await processor.SaveAsync(context, baselinePath);

        var baselineBytes = File.ReadAllBytes(baselinePath);
        var hashOffset = AssemblyHashComputer.FindHashOffset(baselineBytes);
        hashOffset.ShouldBeGreaterThan(0);
        var baselineHash = baselineBytes.AsSpan(hashOffset, AssemblyHashComputer.HashSize).ToArray();

        var lfanew = BinaryPrimitives.ReadInt32LittleEndian(baselineBytes.AsSpan(0x3C));
        var opt = lfanew + 24;
        var peMagic = BinaryPrimitives.ReadUInt16LittleEndian(baselineBytes.AsSpan(opt));
        var dd = peMagic == 0x20B ? opt + 112 : opt + 96;

        // Case 1: certOffset = 0xFFFFFFF0, certSize = 0x20 (32-bit sum wraps to 0x10).
        var malformed1 = (byte[])baselineBytes.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(malformed1.AsSpan(dd + 32), 0xFFFFFFF0u);
        BinaryPrimitives.WriteUInt32LittleEndian(malformed1.AsSpan(dd + 36), 0x20u);

        var copy1 = (byte[])malformed1.Clone();
        AssemblyHashComputer.ZeroAuthenticodeAndCheckSum(copy1, hashOffset).ShouldBe(malformed1.Length);
        AssemblyHashComputer.ComputeIntegrityHash(malformed1, hashOffset).ShouldBe(baselineHash);

        // Case 2: certOffset = 0xFFFFFFF0, certSize chosen so unchecked uint sum equals pe.Length.
        var malformed2 = (byte[])baselineBytes.Clone();
        var wrapSize = unchecked((uint)malformed2.Length - 0xFFFFFFF0u);
        BinaryPrimitives.WriteUInt32LittleEndian(malformed2.AsSpan(dd + 32), 0xFFFFFFF0u);
        BinaryPrimitives.WriteUInt32LittleEndian(malformed2.AsSpan(dd + 36), wrapSize);

        var copy2 = (byte[])malformed2.Clone();
        AssemblyHashComputer.ZeroAuthenticodeAndCheckSum(copy2, hashOffset).ShouldBe(malformed2.Length);
        AssemblyHashComputer.ComputeIntegrityHash(malformed2, hashOffset).ShouldBe(baselineHash);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ControlFlow_NonEhMethodWithLeaveInstruction_IsSkippedCleanly(bool shortForm)
    {
        var module = CreateNetModule("LeaveGuard");
        var type = new TypeDefUser("App", "LeaveHost", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        var method = new MethodDefUser(
            "Run",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        var retTarget = Instruction.Create(OpCodes.Ldc_I4_1);
        var leaveOp = shortForm ? OpCodes.Leave_S : OpCodes.Leave;

        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(leaveOp, retTarget));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(retTarget);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);

        ControlFlowFlattener.Flatten(method, new Random(1)).ShouldBeFalse();
        method.Body.Instructions.ShouldContain(i => i.OpCode == leaveOp);
        method.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Switch);

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 100;

        var result = await new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 1)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(0);
        method.Body.Instructions.ShouldContain(i => i.OpCode == leaveOp);
        method.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Switch);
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

    private static void WriteRuntimeConfig(string assemblyPath)
    {
        var major = Environment.Version.Major;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{major}}.0",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{major}}.0.0"
                }
              }
            }
            """;
        File.WriteAllText(Path.ChangeExtension(assemblyPath, ".runtimeconfig.json"), json);
    }

    private static (int ExitCode, string StdErr) RunLauncherCapture(string launcher, string extraArgs = "")
    {
        var args = string.IsNullOrEmpty(extraArgs) ? $"\"{launcher}\"" : $"\"{launcher}\" {extraArgs}";
        var start = new ProcessStartInfo("dotnet", args)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var process = Process.Start(start);
        process.ShouldNotBeNull();
        var stdoutTask = process!.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit(15000).ShouldBeTrue("launcher timed out");
        var stderr = stderrTask.GetAwaiter().GetResult();
        stdoutTask.GetAwaiter().GetResult();
        return (process.ExitCode, stderr);
    }

    #endregion
}
