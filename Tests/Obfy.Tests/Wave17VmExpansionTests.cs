using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Moq;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Virtualization;
using Obfy.Tests.Virtualization;
using Shouldly;

namespace Obfy.Tests;

public class Wave17VmExpansionTests
{
    private static ObfySettings VmSettings(RuntimeProfile profile) => new()
    {
        Level = ObfuscationLevel.Custom,
        RuntimeProfile = profile,
        Virtualization = { Enabled = true }
    };

    private static bool CallsVmRun(MethodDef method) =>
        method.HasBody &&
        method.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call &&
            i.Operand is IMethod m &&
            m.DeclaringType?.FullName == "Obfy.Runtime.Vm" &&
            m.Name == "Run");

    private static void AssertNoDynamicReflectionInVm(ModuleDef module)
    {
        var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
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

        foreach (var method in vmType.Methods)
        {
            if (!method.HasBody || method.Body is null)
                continue;
            foreach (var instr in method.Body.Instructions)
            {
                if (instr.Operand is not IMethod target)
                    continue;
                var key = target.DeclaringType?.FullName + "::" + target.Name;
                forbidden.Contains(key).ShouldBeFalse(
                    $"Static-dispatch VM method {method.FullName} must not call {key}");
            }
        }
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task Vm_Constructors_ReferenceTypesWithInheritanceAndChaining_ExecuteIdentically(RuntimeProfile profile)
    {
        const string source = """
            public class BaseAccount
            {
                public int BaseValue = 10;
                public string Tag;

                public BaseAccount(int seed)
                {
                    BaseValue += seed * 2;
                    int v = BaseValue;
                    Tag = "B:" + v.ToString();
                }
            }

            public class DerivedAccount : BaseAccount
            {
                public int Bonus;
                public int Total;

                public DerivedAccount(int seed, int bonus) : base(seed + 1)
                {
                    Bonus = bonus * 3;
                    Total = BaseValue + Bonus;
                }

                public DerivedAccount(int single) : this(single, single + 5)
                {
                    Total += 100;
                }
            }

            public class EmptyCtor
            {
                public int X;
            }

            public static class Harness
            {
                public static string Run(int seed, int bonus)
                {
                    var d1 = new DerivedAccount(seed, bonus);
                    var d2 = new DerivedAccount(seed);
                    var e = new EmptyCtor();
                    return $"{d1.Tag}|{d1.BaseValue}|{d1.Bonus}|{d1.Total}|{d2.Total}|{e.X}";
                }
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, VmSettings(profile));
        var res = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
            .ObfuscateAsync(context);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var baseCtor = module.Types.Single(t => t.Name == "BaseAccount").FindConstructors().Single();
        var derivedCtors = module.Types.Single(t => t.Name == "DerivedAccount").FindConstructors().ToList();
        var emptyCtor = module.Types.Single(t => t.Name == "EmptyCtor").FindConstructors().Single();

        CallsVmRun(baseCtor).ShouldBeTrue("Non-trivial BaseAccount..ctor must be virtualized.");
        derivedCtors.Count.ShouldBe(2);
        derivedCtors.All(CallsVmRun).ShouldBeTrue("Both non-trivial DerivedAccount..ctors must be virtualized.");
        CallsVmRun(emptyCtor).ShouldBeFalse("Empty trivial constructor should stay skipped.");

        if (profile == RuntimeProfile.NativeAot)
            AssertNoDynamicReflectionInVm(module);

        VmExecuteHarness.Invoke(module, asm =>
        {
            var harness = VmExecuteHarness.GetType(asm, "Harness");
            var actual = (string)harness.GetMethod("Run")!.Invoke(null, [4, 7])!;
            // BaseAccount(5): BaseValue = 10 + 10 = 20, Tag = "B:20"
            // DerivedAccount(4, 7): Bonus = 21, Total = 41
            // DerivedAccount(4) -> this(4, 9): Bonus = 27, Total = 47 + 100 = 147
            actual.ShouldBe("B:20|20|21|41|147|0");
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task Vm_NullableT_PrimitivesStructsByRefAndConstrainedCalls_ExecuteIdentically(RuntimeProfile profile)
    {
        const string source = """
            using System;

            public struct Pair
            {
                public int A;
                public int B;
                public Pair(int a, int b) { A = a; B = b; }
            }

            public static class NullableLib
            {
                public static int Coalesce(int? a, int? b) => (a ?? 10) + (b ?? 20);

                public static int ReadValue(int? x) => x.Value;

                public static string Describe(int? x)
                {
                    string s1 = x.HasValue ? "True" : "False";
                    int d = x.GetValueOrDefault(-1);
                    string s2 = d.ToString();
                    string s3 = x.ToString();
                    int h = x.GetHashCode();
                    string s4 = h.ToString();
                    string s5 = x.Equals(null) ? "True" : "False";
                    string left = string.Concat(s1, ":", s2, ":");
                    string right = string.Concat(s3, ":", s4, ":");
                    return string.Concat(left, right, s5);
                }

                public static object? BoxRoundTrip(object? o)
                {
                    int? n = (int?)o;
                    return n;
                }

                public static bool CheckIsInt(object? o) => o is int?;

                public static int MutateByRef(ref int? target, int? replacement)
                {
                    int before = target ?? -5;
                    target = replacement;
                    return before;
                }

                public static int StructNullable(Pair? p)
                {
                    if (!p.HasValue)
                        return -1;
                    return p.Value.A * 10 + p.Value.B;
                }

                public static string GetRuntimeTypeName(int? x) => x.GetType().Name;
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, VmSettings(profile));
        var res = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
            .ObfuscateAsync(context);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var libType = module.Types.Single(t => t.Name == "NullableLib");
        foreach (var name in new[] { "Coalesce", "ReadValue", "Describe", "BoxRoundTrip", "CheckIsInt", "MutateByRef", "StructNullable", "GetRuntimeTypeName" })
            CallsVmRun(libType.FindMethod(name)!).ShouldBeTrue($"{name} must be virtualized.");

        if (profile == RuntimeProfile.NativeAot)
            AssertNoDynamicReflectionInVm(module);

        VmExecuteHarness.Invoke(module, asm =>
        {
            var lib = VmExecuteHarness.GetType(asm, "NullableLib");
            var pairType = VmExecuteHarness.GetType(asm, "Pair");

            lib.GetMethod("Coalesce")!.Invoke(null, [null, 5]).ShouldBe(15);
            lib.GetMethod("Coalesce")!.Invoke(null, [3, null]).ShouldBe(23);
            lib.GetMethod("Coalesce")!.Invoke(null, [3, 4]).ShouldBe(7);

            lib.GetMethod("ReadValue")!.Invoke(null, [42]).ShouldBe(42);
            var ex = Should.Throw<TargetInvocationException>(() => lib.GetMethod("ReadValue")!.Invoke(null, [null]));
            ex.InnerException.ShouldBeOfType<InvalidOperationException>();

            lib.GetMethod("Describe")!.Invoke(null, [null]).ShouldBe("False:-1::0:True");
            lib.GetMethod("Describe")!.Invoke(null, [77]).ShouldBe("True:77:77:77:False");

            lib.GetMethod("BoxRoundTrip")!.Invoke(null, [null]).ShouldBeNull();
            lib.GetMethod("BoxRoundTrip")!.Invoke(null, [123]).ShouldBe(123);

            lib.GetMethod("CheckIsInt")!.Invoke(null, [5]).ShouldBe(true);
            lib.GetMethod("CheckIsInt")!.Invoke(null, [null]).ShouldBe(false);
            lib.GetMethod("CheckIsInt")!.Invoke(null, ["no"]).ShouldBe(false);

            var refArgs1 = new object?[] { 9, null };
            lib.GetMethod("MutateByRef")!.Invoke(null, refArgs1).ShouldBe(9);
            refArgs1[0].ShouldBeNull();

            var refArgs2 = new object?[] { null, 55 };
            lib.GetMethod("MutateByRef")!.Invoke(null, refArgs2).ShouldBe(-5);
            refArgs2[0].ShouldBe(55);

            lib.GetMethod("StructNullable")!.Invoke(null, [null]).ShouldBe(-1);
            var pair = Activator.CreateInstance(pairType, [4, 7]);
            lib.GetMethod("StructNullable")!.Invoke(null, [pair]).ShouldBe(47);

            lib.GetMethod("GetRuntimeTypeName")!.Invoke(null, [8]).ShouldBe("Int32");
            var nre = Should.Throw<TargetInvocationException>(() => lib.GetMethod("GetRuntimeTypeName")!.Invoke(null, [null]));
            nre.InnerException.ShouldBeOfType<NullReferenceException>();
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task Vm_NativeInts_IntPtrUIntPtrArraysByRefAndBoxing_ExecuteIdentically(RuntimeProfile profile)
    {
        const string source = """
            using System;

            public static class NativeIntLib
            {
                public static nint AddSigned(nint a, int delta) => a + (nint)delta;

                public static nuint ZeroExtendAndAdd(int raw, nuint offset) => (nuint)(uint)raw + offset;

                public static long ArrayRoundTrip(nint a, nint b)
                {
                    var arr = new IntPtr[2];
                    arr[0] = a;
                    arr[1] = b;
                    var a0 = arr[0];
                    var a1 = arr[1];
                    return a0.ToInt64() + a1.ToInt64();
                }

                public static ulong UnsignedArrayRoundTrip(nuint a, nuint b)
                {
                    var arr = new UIntPtr[2];
                    arr[0] = a;
                    arr[1] = b;
                    var a0 = arr[0];
                    var a1 = arr[1];
                    return a0.ToUInt64() + a1.ToUInt64();
                }

                public static long SwapByRef(ref nint x, ref nuint y)
                {
                    var xv = x;
                    var yv = y;
                    long old = xv.ToInt64() + (long)yv.ToUInt64();
                    x = xv + (nint)10;
                    y = yv + (nuint)20;
                    return old;
                }

                public static string BoxTypes(nint a, nuint b)
                {
                    object oa = a;
                    object ob = b;
                    var ua = (nint)oa;
                    var ub = (nuint)ob;
                    string p1 = string.Concat(oa.GetType().Name, ":", ua.ToInt64().ToString());
                    string p2 = string.Concat(ob.GetType().Name, ":", ub.ToUInt64().ToString());
                    return string.Concat(p1, "|", p2);
                }
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, VmSettings(profile));
        var res = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
            .ObfuscateAsync(context);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var libType = module.Types.Single(t => t.Name == "NativeIntLib");
        foreach (var name in new[] { "AddSigned", "ZeroExtendAndAdd", "ArrayRoundTrip", "UnsignedArrayRoundTrip", "SwapByRef", "BoxTypes" })
            CallsVmRun(libType.FindMethod(name)!).ShouldBeTrue($"{name} must be virtualized.");

        if (profile == RuntimeProfile.NativeAot)
            AssertNoDynamicReflectionInVm(module);

        VmExecuteHarness.Invoke(module, asm =>
        {
            var lib = VmExecuteHarness.GetType(asm, "NativeIntLib");

            ((IntPtr)lib.GetMethod("AddSigned")!.Invoke(null, [new IntPtr(100), -25])!).ToInt64().ShouldBe(75L);
            ((UIntPtr)lib.GetMethod("ZeroExtendAndAdd")!.Invoke(null, [-1, new UIntPtr(1)])!).ToUInt64()
                .ShouldBe((ulong)uint.MaxValue + 1UL);
            lib.GetMethod("ArrayRoundTrip")!.Invoke(null, [new IntPtr(12), new IntPtr(30)]).ShouldBe(42L);
            lib.GetMethod("UnsignedArrayRoundTrip")!.Invoke(null, [new UIntPtr(50), new UIntPtr(7)]).ShouldBe(57UL);

            var refArgs = new object?[] { new IntPtr(5), new UIntPtr(8) };
            lib.GetMethod("SwapByRef")!.Invoke(null, refArgs).ShouldBe(13L);
            ((IntPtr)refArgs[0]!).ToInt64().ShouldBe(15L);
            ((UIntPtr)refArgs[1]!).ToUInt64().ShouldBe(28UL);

            lib.GetMethod("BoxTypes")!.Invoke(null, [new IntPtr(9), new UIntPtr(11)])
                .ShouldBe("IntPtr:9|UIntPtr:11");
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task Vm_FilterEh_TwoPassOrderExceptionInFilterAndRethrow_ExecuteIdentically(RuntimeProfile profile)
    {
        const string source = """
            using System;

            public static class FilterEhLib
            {
                internal static bool ThrowingPredicate(Exception ex)
                {
                    if (ex.Message == "crash-filter")
                        throw new ArithmeticException("filter-boom");
                    return ex.Message == "hit1";
                }

                public static string Dispatch(string msg)
                {
                    try
                    {
                        throw new InvalidOperationException(msg);
                    }
                    catch (InvalidOperationException ex) when (ThrowingPredicate(ex))
                    {
                        return "C1:" + ex.Message;
                    }
                    catch (InvalidOperationException ex) when (ex.Message == "hit2")
                    {
                        return "C2:" + ex.Message;
                    }
                    catch (Exception ex)
                    {
                        return "FALLBACK:" + ex.Message;
                    }
                }

                public static string VerifyTwoPassOrder(string msg)
                {
                    string log = "";
                    try
                    {
                        try
                        {
                            log += "T;";
                            throw new InvalidOperationException(msg);
                        }
                        finally
                        {
                            log += "FIN;";
                        }
                    }
                    catch (InvalidOperationException ex) when (RecordFilter(ref log, "F1", ex.Message == "no"))
                    {
                        log += "H1;";
                    }
                    catch (InvalidOperationException ex) when (RecordFilter(ref log, "F2", ex.Message == "yes"))
                    {
                        log += "H2;";
                    }
                    return log;
                }

                internal static bool RecordFilter(ref string log, string tag, bool result)
                {
                    log += tag + ";";
                    return result;
                }

                public static string RethrowFromFilterHandler()
                {
                    try
                    {
                        try
                        {
                            throw new ArgumentException("orig-msg");
                        }
                        catch (Exception ex) when (ex.Message == "orig-msg")
                        {
                            throw;
                        }
                    }
                    catch (ArgumentException ex)
                    {
                        return "RECAUGHT:" + ex.Message;
                    }
                }
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, VmSettings(profile));
        var res = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
            .ObfuscateAsync(context);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var libType = module.Types.Single(t => t.Name == "FilterEhLib");
        foreach (var name in new[] { "Dispatch", "VerifyTwoPassOrder", "RethrowFromFilterHandler" })
            CallsVmRun(libType.FindMethod(name)!).ShouldBeTrue($"{name} must be virtualized.");

        if (profile == RuntimeProfile.NativeAot)
            AssertNoDynamicReflectionInVm(module);

        VmExecuteHarness.Invoke(module, asm =>
        {
            var lib = VmExecuteHarness.GetType(asm, "FilterEhLib");

            lib.GetMethod("Dispatch")!.Invoke(null, ["hit1"]).ShouldBe("C1:hit1");
            lib.GetMethod("Dispatch")!.Invoke(null, ["hit2"]).ShouldBe("C2:hit2");
            // Exception inside filter must be swallowed as false, falling through to FALLBACK.
            lib.GetMethod("Dispatch")!.Invoke(null, ["crash-filter"]).ShouldBe("FALLBACK:crash-filter");
            lib.GetMethod("Dispatch")!.Invoke(null, ["other"]).ShouldBe("FALLBACK:other");

            // ECMA-335 2-pass order: BOTH F1 and F2 run BEFORE inner FIN runs, then H2 runs!
            lib.GetMethod("VerifyTwoPassOrder")!.Invoke(null, ["yes"]).ShouldBe("T;F1;F2;FIN;H2;");

            // Rethrow inside filter handler preserves original ArgumentException.
            lib.GetMethod("RethrowFromFilterHandler")!.Invoke(null, null).ShouldBe("RECAUGHT:orig-msg");
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task Vm_OpenGenericMethodsAndTypes_VirtualizeAndExecuteIdentically(RuntimeProfile profile)
    {
        const string source = """
            using System;
            using System.Collections.Generic;

            public sealed class GenericHolder<T>
            {
                public int Compute(int x) => (x * 5) + 3;
                public T Pick(T a, T b, bool first) => first ? a : b;
            }

            public static class GenericOps
            {
                public static T Choose<T>(T left, T right, bool useLeft) => useLeft ? left : right;

                public static void Swap<T>(ref T a, ref T b)
                {
                    T tmp = a;
                    a = b;
                    b = tmp;
                }

                // Compound open generic signature (List<T>) must stay cleanly skipped.
                public static int ListCount<T>(List<T> items) => items.Count;
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, VmSettings(profile));
        var res = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
            .ObfuscateAsync(context);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var holderType = module.Types.Single(t => t.Name == "GenericHolder`1");
        var opsType = module.Types.Single(t => t.Name == "GenericOps");

        CallsVmRun(holderType.FindMethod("Compute")!).ShouldBeTrue();
        CallsVmRun(holderType.FindMethod("Pick")!).ShouldBeTrue();
        CallsVmRun(opsType.FindMethod("Choose")!).ShouldBeTrue();
        CallsVmRun(opsType.FindMethod("Swap")!).ShouldBeTrue();
        CallsVmRun(opsType.FindMethod("ListCount")!).ShouldBeFalse("Compound open generic List<T> should remain skipped.");

        if (profile == RuntimeProfile.NativeAot)
            AssertNoDynamicReflectionInVm(module);

        VmExecuteHarness.Invoke(module, asm =>
        {
            var holderOpen = asm.GetType("GenericHolder`1")!;
            var ops = asm.GetType("GenericOps")!;

            // Value-type instantiation
            var intHolderType = holderOpen.MakeGenericType(typeof(int));
            var intHolder = Activator.CreateInstance(intHolderType)!;
            intHolderType.GetMethod("Compute")!.Invoke(intHolder, [6]).ShouldBe(33);
            intHolderType.GetMethod("Pick")!.Invoke(intHolder, [10, 20, true]).ShouldBe(10);
            intHolderType.GetMethod("Pick")!.Invoke(intHolder, [10, 20, false]).ShouldBe(20);

            // Reference-type instantiation
            var strHolderType = holderOpen.MakeGenericType(typeof(string));
            var strHolder = Activator.CreateInstance(strHolderType)!;
            strHolderType.GetMethod("Pick")!.Invoke(strHolder, ["alpha", "beta", false]).ShouldBe("beta");

            // Generic static method Choose<T> & Swap<T> (value type + reference type)
            ops.GetMethod("Choose")!.MakeGenericMethod(typeof(int)).Invoke(null, [7, 9, true]).ShouldBe(7);
            ops.GetMethod("Choose")!.MakeGenericMethod(typeof(string)).Invoke(null, ["a", "b", false]).ShouldBe("b");

            var intSwapArgs = new object?[] { 11, 22 };
            ops.GetMethod("Swap")!.MakeGenericMethod(typeof(int)).Invoke(null, intSwapArgs);
            intSwapArgs[0].ShouldBe(22);
            intSwapArgs[1].ShouldBe(11);

            var strSwapArgs = new object?[] { "first", "second" };
            ops.GetMethod("Swap")!.MakeGenericMethod(typeof(string)).Invoke(null, strSwapArgs);
            strSwapArgs[0].ShouldBe("second");
            strSwapArgs[1].ShouldBe("first");

            // Skipped compound generic still works
            var list = new List<string> { "x", "y", "z" };
            ops.GetMethod("ListCount")!.MakeGenericMethod(typeof(string)).Invoke(null, [list]).ShouldBe(3);
            return null;
        });
    }

    [Fact]
    public void Vm_RollingKeystream_ChangesCiphertextBasedOnPrecedingInstructionChain()
    {
        var seed = new byte[32];
        for (var i = 0; i < seed.Length; i++)
            seed[i] = (byte)(i * 11 + 3);
        var opMap = VmSeed.CreateOpMap(seed);
        var xorKey = VmSeed.CreateXorKey(seed);

        // Two methods of identical length where the final instruction (offset 6: LdcI4 42, Ret) is IDENTICAL,
        // but the preceding instruction at offset 0 differs (LdcI4 vs LdcR4 of the same 5-byte width).
        var blobA = new byte[]
        {
            (byte)VmOp.LdcI4, 1, 0, 0, 0, (byte)VmOp.Pop,
            (byte)VmOp.LdcI4, 42, 0, 0, 0, (byte)VmOp.Ret
        };
        var blobB = new byte[]
        {
            (byte)VmOp.LdcR4, 1, 0, 0, 0, (byte)VmOp.Pop,
            (byte)VmOp.LdcI4, 42, 0, 0, 0, (byte)VmOp.Ret
        };

        VmSeed.Apply(blobA, [0], opMap, xorKey);
        VmSeed.Apply(blobB, [0], opMap, xorKey);

        // Because the rolling state depends on the preceding opcode chain, identical bytecode at offsets 6..11
        // must produce different ciphertext bytes!
        blobA.AsSpan(6, 6).SequenceEqual(blobB.AsSpan(6, 6)).ShouldBeFalse(
            "Rolling keystream must encrypt identical trailing instructions differently when preceding opcodes differ.");
    }
}
