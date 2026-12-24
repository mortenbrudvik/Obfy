using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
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
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using FieldAttributes = dnlib.DotNet.FieldAttributes;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public class Wave7ControlFlowAndAntiDebugPolishTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave7");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region OBF-021: Branchless Conditional State Transitions & EH-Internal Flattening

    [Fact]
    public void ControlFlowFlattener_EmitsBranchlessStateTransitions_AcrossIntLongDoubleNaNAndObject()
    {
        var module = CreateNetModule("BranchlessAllTypes");
        var type = new TypeDefUser("Wave7", "Comparisons", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        var i32 = module.CorLibTypes.Int32;
        var i64 = module.CorLibTypes.Int64;
        var r8 = module.CorLibTypes.Double;
        var obj = module.CorLibTypes.Object;

        var cases = new (string Name, TypeSig ArgType, OpCode BranchOp, OpCode ExpectedCmp, bool NegatedCeq)[]
        {
            ("IntEq", i32, OpCodes.Beq_S, OpCodes.Ceq, false),
            ("IntNe", i32, OpCodes.Bne_Un_S, OpCodes.Ceq, true),
            ("IntLt", i32, OpCodes.Blt_S, OpCodes.Clt, false),
            ("IntLtUn", i32, OpCodes.Blt_Un_S, OpCodes.Clt_Un, false),
            ("IntGt", i32, OpCodes.Bgt_S, OpCodes.Cgt, false),
            ("IntGtUn", i32, OpCodes.Bgt_Un_S, OpCodes.Cgt_Un, false),
            ("LongEq", i64, OpCodes.Beq, OpCodes.Ceq, false),
            ("LongLt", i64, OpCodes.Blt, OpCodes.Clt, false),
            ("DoubleEq", r8, OpCodes.Beq_S, OpCodes.Ceq, false),
            ("DoubleNe", r8, OpCodes.Bne_Un_S, OpCodes.Ceq, true),
            ("DoubleLt", r8, OpCodes.Blt_S, OpCodes.Clt, false),
            ("DoubleLtUn", r8, OpCodes.Blt_Un_S, OpCodes.Clt_Un, false),
            ("DoubleGt", r8, OpCodes.Bgt_S, OpCodes.Cgt, false),
            ("DoubleGtUn", r8, OpCodes.Bgt_Un_S, OpCodes.Cgt_Un, false),
            ("ObjEq", obj, OpCodes.Beq_S, OpCodes.Ceq, false),
            ("ObjNe", obj, OpCodes.Bne_Un_S, OpCodes.Ceq, true)
        };

        var random = new Random(2026);
        foreach (var (name, argType, branchOp, expectedCmp, negatedCeq) in cases)
        {
            var method = AddTwoArgBranchMethod(type, name, argType, branchOp);
            ControlFlowFlattener.Flatten(method, random).ShouldBeTrue($"{name} should flatten");

            var ins = method.Body.Instructions;
            ins.ShouldContain(i => i.OpCode == OpCodes.Switch);

            // Must emit ZERO non-switch conditional branches (branchless state transition replaced the jump).
            ins.Where(i => i.OpCode.FlowControl == FlowControl.Cond_Branch && i.OpCode != OpCodes.Switch)
                .ShouldBeEmpty($"{name} should use branchless transition instead of conditional jump");

            AssertHasBranchlessTransitionPattern(ins, method.Body.Variables, method.Body.Variables.Last(), expectedCmp, negatedCeq);
        }

        var outputPath = Path.Combine(_dir, "BranchlessAllTypes.obf.dll");
        module.Write(outputPath);

        var alc = new AssemblyLoadContext($"w7-branchless-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var t = asm.GetType("Wave7.Comparisons")!;

            ((int)t.GetMethod("IntEq")!.Invoke(null, [7, 7])!).ShouldBe(10);
            ((int)t.GetMethod("IntEq")!.Invoke(null, [7, 8])!).ShouldBe(20);
            ((int)t.GetMethod("IntNe")!.Invoke(null, [7, 8])!).ShouldBe(10);
            ((int)t.GetMethod("IntNe")!.Invoke(null, [7, 7])!).ShouldBe(20);
            ((int)t.GetMethod("IntLt")!.Invoke(null, [-5, 3])!).ShouldBe(10);
            ((int)t.GetMethod("IntLt")!.Invoke(null, [3, -5])!).ShouldBe(20);
            ((int)t.GetMethod("IntLtUn")!.Invoke(null, [3, -1])!).ShouldBe(10);
            ((int)t.GetMethod("IntLtUn")!.Invoke(null, [-1, 3])!).ShouldBe(20);
            ((int)t.GetMethod("IntGt")!.Invoke(null, [9, -2])!).ShouldBe(10);
            ((int)t.GetMethod("IntGt")!.Invoke(null, [-2, 9])!).ShouldBe(20);
            ((int)t.GetMethod("IntGtUn")!.Invoke(null, [-1, 5])!).ShouldBe(10);
            ((int)t.GetMethod("IntGtUn")!.Invoke(null, [5, -1])!).ShouldBe(20);

            ((int)t.GetMethod("LongEq")!.Invoke(null, [1L << 40, 1L << 40])!).ShouldBe(10);
            ((int)t.GetMethod("LongEq")!.Invoke(null, [1L << 40, (1L << 40) + 1])!).ShouldBe(20);
            ((int)t.GetMethod("LongLt")!.Invoke(null, [-100L, 100L])!).ShouldBe(10);
            ((int)t.GetMethod("LongLt")!.Invoke(null, [100L, -100L])!).ShouldBe(20);

            // IEEE-754 NaN semantics must be preserved identically across ordered and unordered comparisons.
            ((int)t.GetMethod("DoubleEq")!.Invoke(null, [1.5, 1.5])!).ShouldBe(10);
            ((int)t.GetMethod("DoubleEq")!.Invoke(null, [double.NaN, double.NaN])!).ShouldBe(20);
            ((int)t.GetMethod("DoubleNe")!.Invoke(null, [double.NaN, 1.0])!).ShouldBe(10);
            ((int)t.GetMethod("DoubleNe")!.Invoke(null, [2.5, 2.5])!).ShouldBe(20);
            ((int)t.GetMethod("DoubleLt")!.Invoke(null, [double.NaN, 1.0])!).ShouldBe(20);
            ((int)t.GetMethod("DoubleLt")!.Invoke(null, [1.0, 2.0])!).ShouldBe(10);
            ((int)t.GetMethod("DoubleLtUn")!.Invoke(null, [double.NaN, 1.0])!).ShouldBe(10);
            ((int)t.GetMethod("DoubleLtUn")!.Invoke(null, [2.0, 1.0])!).ShouldBe(20);
            ((int)t.GetMethod("DoubleGt")!.Invoke(null, [double.NaN, 1.0])!).ShouldBe(20);
            ((int)t.GetMethod("DoubleGt")!.Invoke(null, [3.0, 1.0])!).ShouldBe(10);
            ((int)t.GetMethod("DoubleGtUn")!.Invoke(null, [double.NaN, 1.0])!).ShouldBe(10);
            ((int)t.GetMethod("DoubleGtUn")!.Invoke(null, [1.0, 3.0])!).ShouldBe(20);

            var o1 = new object();
            var o2 = new object();
            ((int)t.GetMethod("ObjEq")!.Invoke(null, [o1, o1])!).ShouldBe(10);
            ((int)t.GetMethod("ObjEq")!.Invoke(null, [o1, o2])!).ShouldBe(20);
            ((int)t.GetMethod("ObjEq")!.Invoke(null, [null, null])!).ShouldBe(10);
            ((int)t.GetMethod("ObjEq")!.Invoke(null, [o1, null])!).ShouldBe(20);
            ((int)t.GetMethod("ObjNe")!.Invoke(null, [o1, null])!).ShouldBe(10);
            ((int)t.GetMethod("ObjNe")!.Invoke(null, [null, null])!).ShouldBe(20);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ControlFlow_ReleaseCompiledBranches_FlattenBranchlessAndExecuteIdentically()
    {
        const string source = """
            public static class ReleaseBranchSamples
            {
                public static int CompareInts(int a, int b)
                {
                    int r = 0;
                    if (a == b) r += 1;
                    else r += 2;
                    if (a != b) r += 4;
                    if (a < b) r += 8;
                    if (a > b) r += 16;
                    return r;
                }

                public static int CompareDoubles(double a, double b)
                {
                    if (a == b) return 1;
                    if (a < b) return 2;
                    if (a > b) return 3;
                    return 99; // NaN
                }

                public static int CompareObjects(object? a, object? b)
                {
                    if (a == b)
                        return 100;
                    if (a != null && b == null)
                        return 200;
                    return 300;
                }
            }
            """;

        var inputPath = CompileWithOptimization("ReleaseBranchLib", source, OptimizationLevel.Release);
        var outputPath = Path.Combine(_dir, "ReleaseBranchLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.ControlFlow.Enabled = true;
            settings.ControlFlow.Mode = ControlFlowMode.Switch;
            settings.ControlFlow.Intensity = 100;

            var result = await new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 31)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.MethodsControlFlowObfuscated.ShouldBe(3);

            var type = module.Types.Single(t => t.Name == "ReleaseBranchSamples");
            foreach (var name in new[] { "CompareInts", "CompareDoubles", "CompareObjects" })
            {
                var method = type.FindMethod(name)!;
                method.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Switch);
            }
            type.FindMethod("CompareInts")!.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Neg);
            type.FindMethod("CompareDoubles")!.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Neg);

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"w7-rel-branch-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var t = asm.GetType("ReleaseBranchSamples")!;
            var cmpInts = t.GetMethod("CompareInts")!;
            var cmpDbls = t.GetMethod("CompareDoubles")!;
            var cmpObjs = t.GetMethod("CompareObjects")!;

            ((int)cmpInts.Invoke(null, [5, 5])!).ShouldBe(1);
            ((int)cmpInts.Invoke(null, [2, 5])!).ShouldBe(2 + 4 + 8);
            ((int)cmpInts.Invoke(null, [9, 5])!).ShouldBe(2 + 4 + 16);

            ((int)cmpDbls.Invoke(null, [3.0, 3.0])!).ShouldBe(1);
            ((int)cmpDbls.Invoke(null, [1.0, 3.0])!).ShouldBe(2);
            ((int)cmpDbls.Invoke(null, [5.0, 3.0])!).ShouldBe(3);
            ((int)cmpDbls.Invoke(null, [double.NaN, 1.0])!).ShouldBe(99);
            ((int)cmpDbls.Invoke(null, [double.NaN, double.NaN])!).ShouldBe(99);

            var o = new object();
            ((int)cmpObjs.Invoke(null, [o, o])!).ShouldBe(100);
            ((int)cmpObjs.Invoke(null, [null, null])!).ShouldBe(100);
            ((int)cmpObjs.Invoke(null, [o, null])!).ShouldBe(200);
            ((int)cmpObjs.Invoke(null, [null, o])!).ShouldBe(300);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task ControlFlow_EhInternalFlattening_EmitsSwitchesInsideTryCatchFinallyAndUsing_AndPreservesSemantics(
        RuntimeProfile profile)
    {
        const string source = """
            using System;

            public sealed class TrackedResource : IDisposable
            {
                public int DisposedCount { get; private set; }
                public void Dispose() => DisposedCount++;
            }

            public static class EhInternalSamples
            {
                public static int TryCatchBranches(int x, bool throwOp, bool throwUnknown)
                {
                    int res = 0;
                    try
                    {
                        if (throwUnknown)
                            throw new ArgumentException("uncaught");

                        if (throwOp)
                            throw new InvalidOperationException("caught");

                        for (int i = 1; i <= x; i++)
                        {
                            if (i % 2 == 0)
                                res += i * 3;
                            else
                                res += i;
                        }
                        res += 5;
                    }
                    catch (InvalidOperationException ex)
                    {
                        if (ex.Message.Length > 3)
                            res = 100 + x;
                        else
                            res = 50;
                    }
                    return res;
                }

                public static int TryFinallyBranches(int x, bool throwInside, int[] finallyRuns)
                {
                    int acc = 0;
                    try
                    {
                        if (throwInside)
                            throw new InvalidOperationException("boom");

                        for (int i = 0; i < x; i++)
                        {
                            if (i % 2 == 0)
                                acc += 10;
                            else
                                acc += 1;
                        }
                    }
                    finally
                    {
                        if (x > 0)
                            finallyRuns[0] += 10;
                        else
                            finallyRuns[0] += 1;
                    }
                    return acc;
                }

                public static int UsingBranches(int mode, TrackedResource resource)
                {
                    int sum = 0;
                    using (resource)
                    {
                        if (mode < 0)
                            sum = -1;
                        else if (mode == 0)
                            sum = 42;
                        else
                            sum = mode * 7;
                    }
                    return sum;
                }

                public static int NestedEhLeaves(int x, bool failInner, bool failOuter)
                {
                    int acc = 0;
                    try
                    {
                        try
                        {
                            if (failInner)
                                throw new InvalidOperationException("inner");
                            if (x > 0)
                                acc += x * 2;
                            else
                                acc += 1;
                        }
                        catch (InvalidOperationException)
                        {
                            if (x > 5)
                                acc += 50;
                            else
                                acc += 25;
                        }

                        if (failOuter)
                            throw new ArgumentException("outer");
                    }
                    catch (ArgumentException)
                    {
                        if (acc > 10)
                            acc += 1000;
                        else
                            acc += 500;
                    }
                    return acc;
                }
            }
            """;

        var inputPath = CompileWithOptimization($"EhInternal_{profile}", source, OptimizationLevel.Release);
        var outputPath = Path.Combine(_dir, $"EhInternal_{profile}.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.RuntimeProfile = profile;
            settings.ControlFlow.Enabled = true;
            settings.ControlFlow.Mode = ControlFlowMode.Switch;
            settings.ControlFlow.Intensity = 100;

            var result = await new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 88)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.MethodsControlFlowObfuscated.ShouldBe(4);

            var host = module.Types.Single(t => t.Name == "EhInternalSamples");

            // TryCatchBranches: switch inside both try and catch regions!
            var tryCatch = host.FindMethod("TryCatchBranches")!;
            tryCatch.Body.HasExceptionHandlers.ShouldBeTrue();
            var tcEh = tryCatch.Body.ExceptionHandlers.Single(e => e.HandlerType == ExceptionHandlerType.Catch);
            CountSwitchesInRange(tryCatch.Body, tcEh.TryStart, tcEh.TryEnd).ShouldBeGreaterThanOrEqualTo(1);
            CountSwitchesInRange(tryCatch.Body, tcEh.HandlerStart, tcEh.HandlerEnd).ShouldBeGreaterThanOrEqualTo(1);

            // TryFinallyBranches: switch inside both try and finally regions!
            var tryFinally = host.FindMethod("TryFinallyBranches")!;
            tryFinally.Body.HasExceptionHandlers.ShouldBeTrue();
            var tfEh = tryFinally.Body.ExceptionHandlers.Single(e => e.HandlerType == ExceptionHandlerType.Finally);
            CountSwitchesInRange(tryFinally.Body, tfEh.TryStart, tfEh.TryEnd).ShouldBeGreaterThanOrEqualTo(1);
            CountSwitchesInRange(tryFinally.Body, tfEh.HandlerStart, tfEh.HandlerEnd).ShouldBeGreaterThanOrEqualTo(1);

            // UsingBranches: switch inside using (try and/or finally)
            var usingMethod = host.FindMethod("UsingBranches")!;
            usingMethod.Body.HasExceptionHandlers.ShouldBeTrue();
            usingMethod.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Switch);

            // NestedEhLeaves: inner leaf EH regions flattened cleanly without breaking outer handlers
            var nested = host.FindMethod("NestedEhLeaves")!;
            nested.Body.HasExceptionHandlers.ShouldBeTrue();
            nested.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Switch);

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"w7-eh-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var trackedType = asm.GetType("TrackedResource")!;
            var host = asm.GetType("EhInternalSamples")!;

            var tryCatch = host.GetMethod("TryCatchBranches")!;
            // Normal path: i=1 (1) + i=2 (6) + i=3 (3) + i=4 (12) + 5 = 27
            ((int)tryCatch.Invoke(null, [4, false, false])!).ShouldBe(27);
            // Caught path: "caught".Length > 3 -> 100 + 4 = 104
            ((int)tryCatch.Invoke(null, [4, true, false])!).ShouldBe(104);
            // Uncaught path: ArgumentException propagates cleanly
            var tie1 = Should.Throw<TargetInvocationException>(() => tryCatch.Invoke(null, [4, false, true]));
            tie1.InnerException.ShouldBeOfType<ArgumentException>();

            var tryFinally = host.GetMethod("TryFinallyBranches")!;
            var tfRunsNormal = new int[1];
            ((int)tryFinally.Invoke(null, [3, false, tfRunsNormal])!).ShouldBe(10 + 1 + 10);
            tfRunsNormal[0].ShouldBe(10);

            var tfRunsThrow = new int[1];
            var tie2 = Should.Throw<TargetInvocationException>(() => tryFinally.Invoke(null, [0, true, tfRunsThrow]));
            tie2.InnerException.ShouldBeOfType<InvalidOperationException>();
            tfRunsThrow[0].ShouldBe(1);

            var usingMethod = host.GetMethod("UsingBranches")!;
            var resObj = Activator.CreateInstance(trackedType)!;
            ((int)usingMethod.Invoke(null, [3, resObj])!).ShouldBe(21);
            ((int)trackedType.GetProperty("DisposedCount")!.GetValue(resObj)!).ShouldBe(1);

            var nested = host.GetMethod("NestedEhLeaves")!;
            ((int)nested.Invoke(null, [4, false, false])!).ShouldBe(8);
            ((int)nested.Invoke(null, [6, true, false])!).ShouldBe(50);
            ((int)nested.Invoke(null, [6, true, true])!).ShouldBe(1050);
            ((int)nested.Invoke(null, [0, false, true])!).ShouldBe(501);
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region OBF-023: AntiDebug DOTNET_STARTUP_HOOKS, macOS sysctl P_TRACED, & Stealth RASP

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task AntiDebug_EmitsDotnetStartupHooksAndMacOsSysctlChecks_RespectingRuntimeProfile(
        RuntimeProfile profile)
    {
        const string source = """
            public static class ProtectedWorker
            {
                public static int Calc(int x) => x * 3 + 7;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"AdChecks_{profile}", source);
        var outputPath = Path.Combine(_dir, $"AdChecks_{profile}.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.RuntimeProfile = profile;
            settings.Protection.AntiDebug = true;

            var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var anti = module.Types.Single(t => t.Name == "<AntiDebug>");
            InlineStringTestHelper.AssertZeroLdstrInType(anti);

            var check = anti.FindMethod("Check")!;
            var checkDecoded = InlineStringTestHelper.GetDecodedStrings(check);
            checkDecoded.ShouldContain("DOTNET_STARTUP_HOOKS");
            check.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "IsNullOrEmpty").ShouldBeTrue();

            var isUnixTraced = anti.FindMethod("IsUnixTraced")!;
            if (profile == RuntimeProfile.Default)
            {
                var getpid = anti.FindMethod("getpid");
                var sysctl = anti.FindMethod("sysctl");
                getpid.ShouldNotBeNull();
                sysctl.ShouldNotBeNull();
                getpid!.IsPinvokeImpl.ShouldBeTrue();
                sysctl!.IsPinvokeImpl.ShouldBeTrue();
                getpid.ImplMap!.Module.Name.String.ShouldBe("libc");
                sysctl.ImplMap!.Module.Name.String.ShouldBe("libc");

                var isMacOsTraced = anti.FindMethod("IsMacOsTraced");
                isMacOsTraced.ShouldNotBeNull();
                var macCalleeNames = isMacOsTraced!.Body.Instructions
                    .Select(i => i.Operand as IMethod)
                    .Where(m => m != null)
                    .Select(m => m!.Name.String)
                    .ToList();
                macCalleeNames.ShouldContain("getpid");
                macCalleeNames.ShouldContain("sysctl");
                macCalleeNames.ShouldContain("ToInt32");

                var catchNames = isMacOsTraced.Body.ExceptionHandlers
                    .Select(h => h.CatchType?.Name.String)
                    .ToList();
                catchNames.ShouldContain("DllNotFoundException");
                catchNames.ShouldContain("EntryPointNotFoundException");

                isUnixTraced.Body.Instructions
                    .Any(i => i.Operand is IMethod m && m.Name == "IsMacOsTraced")
                    .ShouldBeTrue();
            }
            else
            {
                anti.Methods.ShouldNotContain(m => m.IsPinvokeImpl);
                anti.FindMethod("IsMacOsTraced").ShouldBeNull();
                isUnixTraced.Body.Instructions
                    .Any(i => i.Operand is IMethod m && m.Name == "IsMacOsTraced")
                    .ShouldBeFalse();
            }

            module.Write(outputPath);
        }

        if (CanSafelyExecuteAntiDebugInProcess())
        {
            var alc = new AssemblyLoadContext($"w7-ad-clean-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(outputPath);
                ((int)asm.GetType("ProtectedWorker")!.GetMethod("Calc")!.Invoke(null, [5])!).ShouldBe(22);
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public async Task AntiDebugStealth_OmitsExitAndFailFast_WiresCorruptBridge_AndRunsCleanlyWithoutDebugger()
    {
        const string source = """
            public static class StealthTarget
            {
                public static int Ping(int x) => x + 10;
                public static string Reveal() => "STEALTH_BRIDGE_KEY_OK_2026";
            }
            """;

        const string runnerSource = """
            using System;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("w7-stealth-clean", isCollectible: true);
                    var asm = alc.LoadFromAssemblyPath(args[0]);
                    var t = asm.GetType("StealthTarget")!;
                    var ping = (int)t.GetMethod("Ping")!.Invoke(null, [32])!;
                    var secret = (string)t.GetMethod("Reveal")!.Invoke(null, null)!;
                    Console.WriteLine($"PING={ping}");
                    Console.WriteLine($"SECRET={secret}");
                    return ping;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "StealthCleanLib", source);
        var outputPath = Path.Combine(_dir, "StealthCleanLib.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "StealthCleanRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDebugStealth = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var module = context.Module!;
        var antiDebug = module.Types.Single(t => t.Name == "<AntiDebug>");
        InlineStringTestHelper.AssertZeroLdstrInType(antiDebug);
        antiDebug.FindField("_tainted").ShouldNotBeNull();
        antiDebug.FindField("_stealthTicks").ShouldNotBeNull();

        // Stealth mode must NEVER emit Environment.Exit or Environment.FailFast anywhere in <AntiDebug>.
        foreach (var method in antiDebug.Methods.Where(m => m.HasBody))
        {
            var calledNames = method.Body.Instructions
                .Select(i => i.Operand as IMethod)
                .Where(m => m != null)
                .Select(m => m!.Name.String)
                .ToList();
            calledNames.ShouldNotContain("Exit");
            calledNames.ShouldNotContain("FailFast");
        }

        var onDetected = antiDebug.FindMethod("OnDetected");
        onDetected.ShouldNotBeNull();

        var antiTamper = module.Types.Single(t => t.Name == "<AntiTamper>");
        var corruptBridge = antiTamper.FindMethod("CorruptBridge");
        corruptBridge.ShouldNotBeNull();
        corruptBridge!.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Volatile);
        corruptBridge.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Xor);

        // <AntiDebug>.OnDetected() must call <AntiTamper>::CorruptBridge() first.
        onDetected!.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Call);
        ((IMethod)onDetected.Body.Instructions[0].Operand!).Name.String.ShouldBe("CorruptBridge");

        await processor.SaveAsync(context, outputPath);

        var (exit, stdout, stderr) = RunProcessCleanEnv(runnerPath, $"\"{outputPath}\"");
        exit.ShouldBe(42, stderr);
        stdout.ShouldContain("PING=42");
        stdout.ShouldContain("SECRET=STEALTH_BRIDGE_KEY_OK_2026");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AntiDebug_ChildProcessDetectsDotnetStartupHooks_ExitsInNormalMode_ThrowsAndCorruptsInStealthMode(
        bool stealth)
    {
        const string source = """
            public static class HookedTarget
            {
                public static int Ping(int x) => x + 1;
                public static string GetSecret() => "OBFY-W7-STARTUP-HOOK-BRIDGE-SECRET";
            }
            """;

        const string runnerSource = """
            using System;
            using System.Reflection;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var stealthMode = bool.Parse(args[0]);
                    var path = args[1];

                    var alc = new AssemblyLoadContext("w7-hook-detect", isCollectible: true);
                    var asm = alc.LoadFromAssemblyPath(path);
                    var t = asm.GetType("HookedTarget")!;
                    var getSecret = t.GetMethod("GetSecret")!;
                    var ping = t.GetMethod("Ping")!;

                    // Set DOTNET_STARTUP_HOOKS before invoking any method so <Module>.cctor -> Check() sees it
                    // without causing CoreCLR startup to attempt loading a non-existent DLL.
                    Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", "hook.dll");

                    if (!stealthMode)
                    {
                        var s = (string)getSecret.Invoke(null, null)!;
                        Console.WriteLine($"UNEXPECTED_SECRET={s}");
                        return 0;
                    }

                    // Call 1 (after .cctor tick 1): tick 2 corrupts _bridge before Decrypt() unmasks key, does not throw yet!
                    var secret = (string)getSecret.Invoke(null, null)!;
                    Console.WriteLine($"STEALTH_SECRET={secret}");

                    // Call 2: tick 3 reaches _stealthTicks >= 3 and throws InvalidOperationException.
                    try
                    {
                        var p = (int)ping.Invoke(null, [10])!;
                        Console.WriteLine($"UNEXPECTED_PING={p}");
                        return 100;
                    }
                    catch (TargetInvocationException tie) when (tie.InnerException is InvalidOperationException)
                    {
                        Console.WriteLine("STEALTH_THREW=InvalidOperationException");
                        return 77;
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"StartupHookTarget_{stealth}", source);
        var outputPath = Path.Combine(_dir, $"StartupHookTarget_{stealth}.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, $"StartupHookRunner_{stealth}", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDebugStealth = stealth;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var (exit, stdout, stderr) = RunProcessCleanEnv(runnerPath, $"{stealth} \"{outputPath}\"");

        if (!stealth)
        {
            exit.ShouldNotBe(0);
            stdout.ShouldNotContain("UNEXPECTED_SECRET=");
            stdout.ShouldNotContain("OBFY-W7-STARTUP-HOOK-BRIDGE-SECRET");
        }
        else
        {
            exit.ShouldBe(77, $"stdout={stdout}\nstderr={stderr}");
            stdout.ShouldContain("STEALTH_SECRET=");
            stdout.ShouldNotContain("OBFY-W7-STARTUP-HOOK-BRIDGE-SECRET");
            stdout.ShouldContain("STEALTH_THREW=InvalidOperationException");
            stdout.ShouldNotContain("UNEXPECTED_PING=");
        }
    }

    [Fact]
    public async Task AntiTamper_DoesNotEmitCorruptBridge_WhenAntiDebugIsFalse()
    {
        const string source = """
            public static class BridgeOnlyTarget
            {
                public static string Secret() => "ANTI_TAMPER_NO_ANTIDEBUG_2026";
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "BridgeNoAntiDebug", source);
        var outputPath = Path.Combine(_dir, "BridgeNoAntiDebug.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.Protection.AntiDebug = false;
        settings.Protection.AntiDebugStealth = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath));
        module.Types.ShouldNotContain(t => t.Name == "<AntiDebug>");

        var antiTamper = module.Types.Single(t => t.Name == "<AntiTamper>");
        antiTamper.FindMethod("CorruptBridge").ShouldBeNull();
        antiTamper.FindField("_bridgeCorrupted").ShouldBeNull();
        antiTamper.FindField("_bridge").ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiTamper_CorruptBridge_UsesAtomicInterlockedCompareExchange_AndNeverDoubleXorsConcurrently()
    {
        const string source = """
            public static class ConcurrentStealthTarget
            {
                public static string Secret() => "ATOMIC_CORRUPT_BRIDGE_SECRET";
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "ConcurrentStealth", source);
        var outputPath = Path.Combine(_dir, "ConcurrentStealth.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDebugStealth = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var context = await processor.LoadAsync(inputPath, settings);
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var module = context.Module!;
        var antiTamper = module.Types.Single(t => t.Name == "<AntiTamper>");
        var corruptBridge = antiTamper.FindMethod("CorruptBridge");
        corruptBridge.ShouldNotBeNull();

        var ins = corruptBridge!.Body.Instructions;
        var compareExchangeIdx = -1;
        var bridgeNullCheckIdx = -1;
        for (var i = 0; i < ins.Count; i++)
        {
            if (bridgeNullCheckIdx < 0 &&
                ins[i].OpCode == OpCodes.Ldsfld &&
                ins[i].Operand is IField fld &&
                fld.Name == "_bridge")
            {
                bridgeNullCheckIdx = i;
            }

            if (ins[i].OpCode == OpCodes.Call &&
                ins[i].Operand is IMethod m &&
                m.DeclaringType?.FullName == "System.Threading.Interlocked" &&
                m.Name == "CompareExchange")
            {
                compareExchangeIdx = i;
                var scope = (m.DeclaringType as TypeRef)?.ResolutionScope as AssemblyRef;
                scope.ShouldNotBeNull();
                scope!.Name.String.ShouldBe(
                    module.CorLibTypes.AssemblyRef.Name == "System.Runtime"
                        ? "System.Threading"
                        : module.CorLibTypes.AssemblyRef.Name.String);
            }
        }

        bridgeNullCheckIdx.ShouldBeGreaterThanOrEqualTo(0);
        compareExchangeIdx.ShouldBeGreaterThan(bridgeNullCheckIdx);

        await processor.SaveAsync(context, outputPath);

        if (CanSafelyExecuteAntiDebugInProcess())
        {
            var alc = new AssemblyLoadContext($"w7-atomic-corrupt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(outputPath);
                var atRuntimeType = asm.GetType("Obfy.Runtime.<AntiTamper>", throwOnError: true)!;
                var verify = atRuntimeType.GetMethod("Verify", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
                var corrupt = atRuntimeType.GetMethod("CorruptBridge", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
                var bridgeField = atRuntimeType.GetField("_bridge", BindingFlags.NonPublic | BindingFlags.Static)!;
                var corruptedField = atRuntimeType.GetField("_bridgeCorrupted", BindingFlags.NonPublic | BindingFlags.Static)!;

                // Ensure _bridge is initialized first.
                verify.Invoke(null, null);
                var originalBridge = ((byte[])bridgeField.GetValue(null)!).ToArray();
                originalBridge.Length.ShouldBe(32);

                // Race CorruptBridge across 16 threads + sequential re-calls; _bridge must be corrupted exactly once!
                using var gate = new ManualResetEventSlim(false);
                var tasks = Enumerable.Range(0, 16)
                    .Select(_ => Task.Run(() =>
                    {
                        gate.Wait();
                        corrupt.Invoke(null, null);
                    }))
                    .ToArray();
                gate.Set();
                await Task.WhenAll(tasks);
                corrupt.Invoke(null, null);

                ((int)corruptedField.GetValue(null)!).ShouldBe(1);
                var afterConcurrent = (byte[])bridgeField.GetValue(null)!;
                afterConcurrent.ShouldNotBe(originalBridge);
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public async Task AntiDebug_IsMacOsTraced_GuardsIntPtrSize8_ExactSize648_AndCachesSysctlFailure()
    {
        const string source = """
            public static class MacGuardSubject
            {
                public static int Value() => 123;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "MacGuardSubject", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath));

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDebug = true;

        var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance)
            .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var antiDebug = module.Types.Single(t => t.Name == "<AntiDebug>");
        var isMacOsTraced = antiDebug.FindMethod("IsMacOsTraced");
        isMacOsTraced.ShouldNotBeNull();

        var ins = isMacOsTraced!.Body.Instructions;

        // 1. Guards with IntPtr.Size == 8 (call IntPtr::get_Size; ldc.i4.8; bne.un ...)
        var foundIntPtrGuard = false;
        for (var i = 0; i <= ins.Count - 3; i++)
        {
            if (ins[i].OpCode == OpCodes.Call &&
                ins[i].Operand is IMethod m &&
                m.DeclaringType?.Name == "IntPtr" &&
                m.Name == "get_Size" &&
                ins[i + 1].IsLdcI4() && ins[i + 1].GetLdcI4Value() == 8 &&
                (ins[i + 2].OpCode == OpCodes.Bne_Un || ins[i + 2].OpCode == OpCodes.Bne_Un_S))
            {
                foundIntPtrGuard = true;
                break;
            }
        }
        foundIntPtrGuard.ShouldBeTrue("IsMacOsTraced must guard with IntPtr.Size == 8.");

        // 2. Requires lenLocal == (IntPtr)648 (exact match, never >= 36)
        var foundExact648Check = false;
        for (var i = 0; i <= ins.Count - 6; i++)
        {
            if (ins[i].IsLdloc() &&
                ins[i + 1].IsLdcI4() &&
                ins[i + 2].IsLdcI4() &&
                ins[i + 3].OpCode == OpCodes.Xor &&
                (ins[i + 1].GetLdcI4Value() ^ ins[i + 2].GetLdcI4Value()) == 648 &&
                ins[i + 4].OpCode == OpCodes.Conv_I &&
                (ins[i + 5].OpCode == OpCodes.Beq || ins[i + 5].OpCode == OpCodes.Beq_S ||
                 ins[i + 5].OpCode == OpCodes.Bne_Un || ins[i + 5].OpCode == OpCodes.Bne_Un_S ||
                 ins[i + 5].OpCode == OpCodes.Ceq))
            {
                foundExact648Check = true;
                break;
            }
        }
        foundExact648Check.ShouldBeTrue("IsMacOsTraced must check lenLocal == (IntPtr)648.");

        // Must NOT contain the old >= 36 check.
        var hasOld36Check = false;
        for (var i = 0; i <= ins.Count - 4; i++)
        {
            if (ins[i].IsLdcI4() && ins[i + 1].IsLdcI4() && ins[i + 2].OpCode == OpCodes.Xor &&
                (ins[i].GetLdcI4Value() ^ ins[i + 1].GetLdcI4Value()) == 36)
            {
                hasOld36Check = true;
                break;
            }
        }
        hasOld36Check.ShouldBeFalse();

        // 3. Sets _unixProbe = -1 when sysctl returns non-zero (rc != 0)
        var foundSysctlProbeCache = false;
        for (var i = 0; i <= ins.Count - 4; i++)
        {
            if (ins[i].OpCode == OpCodes.Call &&
                ins[i].Operand is IMethod m &&
                m.Name == "sysctl" &&
                (ins[i + 1].OpCode == OpCodes.Brtrue || ins[i + 1].OpCode == OpCodes.Brtrue_S) &&
                ins[i + 1].Operand is Instruction target &&
                target.IsLdcI4() && target.GetLdcI4Value() == -1)
            {
                var targetIdx = ins.IndexOf(target);
                if (targetIdx >= 0 && targetIdx + 1 < ins.Count &&
                    ins[targetIdx + 1].OpCode == OpCodes.Stsfld &&
                    ins[targetIdx + 1].Operand is IField f &&
                    f.Name == "_unixProbe")
                {
                    foundSysctlProbeCache = true;
                    break;
                }
            }
        }
        foundSysctlProbeCache.ShouldBeTrue("IsMacOsTraced must set _unixProbe = -1 when sysctl returns non-zero.");
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task AntiDebug_UnixAndMacOsHelpers_JitCompileAndInvokeWithoutInvalidProgram(RuntimeProfile profile)
    {
        const string source = """
            public static class UnixHelperJitSubject
            {
                public static int Value() => 7;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"UnixJit_{profile}", source);
        var outputPath = Path.Combine(_dir, $"UnixJit_{profile}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.Protection.AntiDebug = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Clear <Module>..cctor so preparing/invoking helpers never triggers <AntiDebug>.Check() in-process.
        var moduleCctor = context.Module!.GlobalType.FindStaticConstructor();
        moduleCctor.ShouldNotBeNull();
        moduleCctor!.Body.ExceptionHandlers.Clear();
        moduleCctor.Body.Variables.Clear();
        moduleCctor.Body.Instructions.Clear();
        moduleCctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        moduleCctor.Body.UpdateInstructionOffsets();

        await processor.SaveAsync(context, outputPath);

        var alc = new AssemblyLoadContext($"w7-unix-jit-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(await File.ReadAllBytesAsync(outputPath), writable: false);
            var asm = alc.LoadFromStream(ms);
            var antiDebugType = asm.GetType("Obfy.Runtime.<AntiDebug>", throwOnError: true)!;

            var isUnixTraced = antiDebugType.GetMethod("IsUnixTraced", BindingFlags.NonPublic | BindingFlags.Static);
            isUnixTraced.ShouldNotBeNull();
            RuntimeHelpers.PrepareMethod(isUnixTraced!.MethodHandle);

            var isMacOsTraced = antiDebugType.GetMethod("IsMacOsTraced", BindingFlags.NonPublic | BindingFlags.Static);
            if (profile == RuntimeProfile.Default)
            {
                isMacOsTraced.ShouldNotBeNull();
                RuntimeHelpers.PrepareMethod(isMacOsTraced!.MethodHandle);
            }
            else
            {
                isMacOsTraced.ShouldBeNull();
            }

            var traced = isUnixTraced.Invoke(null, null);
            traced.ShouldBeOfType<bool>();
            if (OperatingSystem.IsWindows() || CanSafelyExecuteAntiDebugInProcess())
            {
                ((bool)traced!).ShouldBeFalse();
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region Helpers

    private string CompileWithOptimization(string assemblyName, string source, OptimizationLevel level)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: level));
        var path = Path.Combine(_dir, assemblyName + ".dll");
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static ModuleDefUser CreateNetModule(string name)
    {
        var module = new ModuleDefUser(
            name,
            Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a"), UTF8String.Empty));
        new AssemblyDefUser(name, new Version(1, 0, 0, 0)).Modules.Add(module);
        return module;
    }

    private static MethodDef AddTwoArgBranchMethod(TypeDef type, string name, TypeSig argType, OpCode branchOp)
    {
        var module = type.Module;
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(module.CorLibTypes.Int32, argType, argType),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        var trueLabel = Instruction.CreateLdcI4(10);
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(branchOp, trueLabel));
        body.Instructions.Add(Instruction.CreateLdcI4(20));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.Instructions.Add(trueLabel);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);
        return method;
    }

    private static void AssertHasBranchlessTransitionPattern(
        IList<Instruction> ins,
        IList<Local> locals,
        Local stateVar,
        OpCode expectedCmp,
        bool negatedCeq)
    {
        var found = false;
        var minOffset = negatedCeq ? 2 : 0;
        for (var i = minOffset; i <= ins.Count - 10; i++)
        {
            var matchesCmp = negatedCeq
                ? ins[i - 2].OpCode == OpCodes.Ceq &&
                  ins[i - 1].IsLdcI4() && ins[i - 1].GetLdcI4Value() == 0 &&
                  ins[i].OpCode == OpCodes.Ceq
                : ins[i].OpCode == expectedCmp;

            if (!matchesCmp)
                continue;

            if (ins[i + 1].OpCode == OpCodes.Neg &&
                ins[i + 2].IsLdcI4() &&
                ins[i + 3].OpCode == OpCodes.And &&
                ins[i + 4].IsLdcI4() &&
                ins[i + 5].OpCode == OpCodes.Xor &&
                ins[i + 6].IsLdloc() && Equals(ins[i + 6].GetLocal(locals), stateVar) &&
                ins[i + 7].OpCode == OpCodes.Xor &&
                ins[i + 8].IsStloc() && Equals(ins[i + 8].GetLocal(locals), stateVar) &&
                ins[i + 9].OpCode == OpCodes.Br)
            {
                found = true;
                break;
            }
        }

        found.ShouldBeTrue($"Expected branchless {expectedCmp} (negated={negatedCeq}) + neg/and/xor/stloc sequence.");
    }

    private static int CountSwitchesInRange(CilBody body, Instruction? start, Instruction? end)
    {
        start.ShouldNotBeNull();
        end.ShouldNotBeNull();
        var startIdx = body.Instructions.IndexOf(start!);
        var endIdx = body.Instructions.IndexOf(end!);
        startIdx.ShouldBeGreaterThanOrEqualTo(0);
        endIdx.ShouldBeGreaterThan(startIdx);

        var count = 0;
        for (var i = startIdx; i < endIdx; i++)
        {
            if (body.Instructions[i].OpCode == OpCodes.Switch)
                count++;
        }

        return count;
    }

    private static bool CanSafelyExecuteAntiDebugInProcess() =>
        !Debugger.IsAttached &&
        !Debugger.IsLogging() &&
        Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") != "1" &&
        Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") != "1" &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS"));

    private static void WriteRuntimeConfig(string exePath)
    {
        var major = Environment.Version.Major;
        var minor = Environment.Version.Minor;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{major}}.{{minor}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{major}}.{{minor}}.0"
                }
              }
            }
            """;
        File.WriteAllText(Path.ChangeExtension(exePath, ".runtimeconfig.json"), json);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcessCleanEnv(string exePath, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{exePath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment.Remove("CORECLR_ENABLE_PROFILING");
        psi.Environment.Remove("COR_ENABLE_PROFILING");
        psi.Environment.Remove("CORECLR_PROFILER");
        psi.Environment.Remove("COR_PROFILER");
        psi.Environment.Remove("DOTNET_STARTUP_HOOKS");

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue("Child process timed out.");
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    #endregion
}
