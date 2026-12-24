using System.Reflection;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Moq;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Virtualization;
using Obfy.Tests.CoreServices;
using Obfy.Tests.Virtualization;
using Shouldly;

namespace Obfy.Tests;

public sealed class Wave8VmTier3Tests
{
    [Fact]
    public void CreateHandlerPermutation_IsSeededBijectionOverOpCountPlusBogusSlots()
    {
        var seedA = new byte[32];
        var seedB = new byte[32];
        seedA[0] = 1;
        seedB[0] = 2;

        var permA1 = VmSeed.CreateHandlerPermutation(seedA);
        var permA2 = VmSeed.CreateHandlerPermutation(seedA);
        var permB = VmSeed.CreateHandlerPermutation(seedB);

        var expectedLength = VmSeed.OpCount + VmSeed.BogusSwitchSlotCount;
        permA1.Length.ShouldBe(expectedLength);
        permA1.ShouldBe(permA2);
        permA1.OrderBy(x => x).ToArray().ShouldBe(Enumerable.Range(0, expectedLength).ToArray());
        permB.OrderBy(x => x).ToArray().ShouldBe(Enumerable.Range(0, expectedLength).ToArray());
        permA1.ShouldNotBe(permB);
    }

    [Fact]
    public async Task PolymorphicDispatch_DifferentSeeds_ProducePermutedSwitchAndDecoyTraps()
    {
        const string source = """
            namespace PolyFixture
            {
                public static class Ops
                {
                    public static int Compute(int a, int b) => (a + b) * 3 - (a ^ b);
                }
            }
            """;

        var (_, vmTypeA) = await ObfuscateFixtureAsync(source, RuntimeProfile.NativeAot, watermarkId: "seed-alpha");
        var (_, vmTypeB) = await ObfuscateFixtureAsync(source, RuntimeProfile.NativeAot, watermarkId: "seed-beta");

        var switchA = GetMainDispatchSwitch(vmTypeA);
        var switchB = GetMainDispatchSwitch(vmTypeB);

        var expectedSlots = VmSeed.OpCount + VmSeed.BogusSwitchSlotCount;
        switchA.Length.ShouldBe(expectedSlots);
        switchB.Length.ShouldBe(expectedSlots);

        var sigA = GetSwitchTargetRelativeIndices(switchA);
        var sigB = GetSwitchTargetRelativeIndices(switchB);
        sigA.ShouldNotBe(sigB);

        var unmaskedMapA = ReadUnmaskedOpMap(vmTypeA);
        var realSlotsA = unmaskedMapA.Where(b => b != 0xFF).Select(b => b - 1).ToHashSet();
        realSlotsA.Count.ShouldBe(VmSeed.OpCount);

        var decoySlotsA = Enumerable.Range(0, expectedSlots).Where(i => !realSlotsA.Contains(i)).ToArray();
        decoySlotsA.Length.ShouldBe(VmSeed.BogusSwitchSlotCount);

        var runBodyA = vmTypeA.FindMethod("Run")!.Body;
        foreach (var decoySlot in decoySlotsA)
        {
            var startIdx = runBodyA.Instructions.IndexOf(switchA[decoySlot]);
            startIdx.ShouldBeGreaterThanOrEqualTo(0);
            var window = runBodyA.Instructions.Skip(startIdx).Take(16).ToArray();
            window.ShouldNotContain(i => i.OpCode == OpCodes.Ldstr);
            window.Any(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "Fault").ShouldBeTrue();
            window.ShouldContain(i => i.OpCode == OpCodes.Throw);
        }
    }

    [Fact]
    public void PolymorphicDispatch_HittingDecoyTrap_ThrowsInvalidOpcode()
    {
        const string source = """
            public static class TrapTarget
            {
                public static int Add(int a, int b) => a + b;
            }
            """;

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var method = VmFixHarness.Find(module, "TrapTarget", "Add");
        var tables = new VmMemberTables();
        var ids = new Dictionary<MethodDef, int> { [method] = 0 };
        VmEncoder.TryEncode(method, ids, tables, out var encoded, out var localCount, out var maxStack, out var skipReason, staticDispatchOnly: true).ShouldBeTrue(skipReason);

        var seed = Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray();
        var opMap = VmSeed.CreateOpMap(seed);
        var xorKey = VmSeed.CreateXorKey(seed);
        var (opMapMask, xorKeyMask, idMask) = VmSeed.CreateMasks(seed);
        var handlerPerm = VmSeed.CreateHandlerPermutation(seed);

        var blob = encoded.ToArray();
        var starts = new[] { 0 };
        VmSeed.Apply(blob, starts, opMap, xorKey);

        var context = PipelineContext.ForAssembly(module, new ObfySettings { RuntimeProfile = RuntimeProfile.NativeAot });
        var vmType = VmImporter.Import(
            context,
            blob,
            starts,
            opMap,
            xorKey,
            tables.Methods,
            tables.Fields,
            tables.Types,
            [method.MethodSig.RetType.ToTypeDefOrRef()],
            method.Parameters.Select(p => p.Type.ToTypeDefOrRef()).ToList(),
            [method.Parameters.Count],
            [(byte)localCount],
            [(byte)maxStack],
            opMapMask,
            xorKeyMask,
            idMask,
            tables.FieldIsStatic,
            staticDispatchOnly: true,
            [method.MethodSig.RetType],
            method.Parameters.Select(p => p.Type).ToList(),
            tables.MethodCallFlags,
            seed: seed);

        var run = vmType.FindMethod("Run")!;
        VmImporter.WriteStub(method, run, 0, idMask);

        // Redirect the wire byte for VmOp.Ret to decoy trap slot 0 inside rva_opMap.
        var retWireByte = Array.FindIndex(opMap, static b => b == (byte)VmOp.Ret);
        retWireByte.ShouldBeGreaterThanOrEqualTo(0);
        var rvaOpMap = vmType.FindField("rva_opMap")!;
        var bogusSlotByte = (byte)(handlerPerm[VmSeed.OpCount] + 1);
        rvaOpMap.InitialValue[retWireByte] = (byte)(bogusSlotByte ^ (byte)(opMapMask ^ (retWireByte * 31)));

        var ex = Should.Throw<TargetInvocationException>(() =>
            ExecuteInIsolatedContext(module, asm =>
            {
                var t = asm.GetType("TrapTarget", throwOnError: true)!;
                return t.GetMethod("Add")!.Invoke(null, [3, 4]);
            }));

        ex.InnerException.ShouldBeOfType<InvalidOperationException>();
        ex.InnerException.Message.ShouldNotContain("invalid opcode");
        ex.InnerException.Message.ShouldNotContain("Obfy");
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task ClosedGenerics_ExecuteAccurately_AcrossProfiles(RuntimeProfile profile)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Linq;

            namespace ClosedGenericFixture
            {
                public static class Pair<T>
                {
                    public static KeyValuePair<T, U> Wrap<U>(T first, U second) => new(first, second);
                }

                public static class Driver
                {
                    public static int ExerciseCollections(int seed)
                    {
                        var list = new List<int>();
                        list.Add(seed);
                        list.Add(seed + 2);
                        list.Add(seed + 5);

                        var sum = 0;
                        foreach (var item in list)
                            sum += item;

                        var dict = new Dictionary<string, int>();
                        dict["alpha"] = sum;
                        dict["beta"] = Array.Empty<int>().Length + Enumerable.Count<int>(list);

                        var pair = Pair<string>.Wrap<int>("total", dict["alpha"] + dict["beta"]);
                        var kvSum = 0;
                        foreach (var kv in dict)
                            kvSum += kv.Value;

                        return pair.Value * 100 + kvSum + pair.Key.Length;
                    }
                }
            }
            """;

        var (module, vmType) = await ObfuscateFixtureAsync(
            source,
            profile,
            assertAllVirtualizedInTypes: ["Driver"],
            expectedSkippedMethods: [("Wrap", VmSkipReasons.Generic)]);

        if (profile != RuntimeProfile.Default)
            AssertVmTypeHasNoDynamicReflectionCalls(vmType);

        var actual = (int)ExecuteInIsolatedContext(module, asm =>
        {
            var driver = asm.GetType("ClosedGenericFixture.Driver", throwOnError: true)!;
            return driver.GetMethod("ExerciseCollections")!.Invoke(null, [10])!;
        })!;

        // list = [10, 12, 15] -> sum = 37; dict["alpha"]=37, dict["beta"]=0+3=3;
        // pair = ("total", 40); kvSum = 40; pair.Key.Length = 5 -> 40*100 + 40 + 5 = 4045.
        actual.ShouldBe(4045);
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task CustomStructs_ExecuteWithValueCopySemantics_AcrossProfiles(RuntimeProfile profile)
    {
        const string source = """
            using System;

            namespace CustomStructFixture
            {
                public struct Counter
                {
                    public int Value;

                    public Counter(int initial)
                    {
                        Value = initial;
                    }

                    public void Add(int delta)
                    {
                        Value += delta;
                    }
                }

                public static class Driver
                {
                    public static int TestNonAliasingCopy(int initial, int delta)
                    {
                        var a = new Counter(initial);
                        var b = a;
                        b.Add(delta);
                        return a.Value * 1000 + b.Value;
                    }

                    public static int TestFieldWriteNonAliasing(int initial, int replacement)
                    {
                        var a = new Counter(initial);
                        var b = a;
                        b.Value = replacement;
                        return a.Value * 1000 + b.Value;
                    }

                    public static int TestInitobjAndExternalStructs()
                    {
                        Counter c = default;
                        c.Add(42);

                        var dt = new DateTime(2025, 1, 15);
                        dt = dt.AddDays(10);

                        var g = new Guid("11223344-5566-7788-99aa-bbccddeeff00");
                        var gs = g.ToString("N");

                        decimal d = new decimal(125);
                        d += 75m;

                        var tuple = (Code: 7, Tag: "ok");
                        return c.Value + dt.Day + gs.Length + (int)d + tuple.Code + tuple.Tag.Length;
                    }

                    public static Counter IncrementCopy(Counter input, int delta)
                    {
                        input.Add(delta);
                        return input;
                    }

                    public static (int Sum, string Label) BuildTuple(int a, int b) => (a + b, "sum");
                }
            }
            """;

        var (module, vmType) = await ObfuscateFixtureAsync(
            source,
            profile,
            assertAllVirtualizedInTypes: ["Driver", "Counter"]);

        if (profile != RuntimeProfile.Default)
            AssertVmTypeHasNoDynamicReflectionCalls(vmType);

        ExecuteInIsolatedContext(module, asm =>
        {
            var driver = asm.GetType("CustomStructFixture.Driver", throwOnError: true)!;
            var counterType = asm.GetType("CustomStructFixture.Counter", throwOnError: true)!;

            var nonAliasing = (int)driver.GetMethod("TestNonAliasingCopy")!.Invoke(null, [10, 5])!;
            nonAliasing.ShouldBe(10015);

            var fieldNonAliasing = (int)driver.GetMethod("TestFieldWriteNonAliasing")!.Invoke(null, [20, 99])!;
            fieldNonAliasing.ShouldBe(20099);

            // 42 + 25 + 32 + 200 + 7 + 2 = 308.
            var externalStructs = (int)driver.GetMethod("TestInitobjAndExternalStructs")!.Invoke(null, null)!;
            externalStructs.ShouldBe(308);

            // External CLR caller mutating a virtualized struct instance method directly and passing/returning structs:
            var origCounter = Activator.CreateInstance(counterType, [100])!;
            var incremented = driver.GetMethod("IncrementCopy")!.Invoke(null, [origCounter, 25])!;
            var valueField = counterType.GetField("Value")!;
            ((int)valueField.GetValue(origCounter)!).ShouldBe(100);
            ((int)valueField.GetValue(incremented)!).ShouldBe(125);

            var boxedTuple = ((int Sum, string Label))driver.GetMethod("BuildTuple")!.Invoke(null, [19, 23])!;
            boxedTuple.Sum.ShouldBe(42);
            boxedTuple.Label.ShouldBe("sum");
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task ByRefAndOut_ExecuteAccurately_AcrossProfiles(RuntimeProfile profile)
    {
        const string source = """
            using System;
            using System.Collections.Generic;

            namespace ByRefFixture
            {
                public struct BoxedScore
                {
                    public int Points;
                    public BoxedScore(int points) { Points = points; }
                }

                public static class Driver
                {
                    public static bool ProcessRefOut(ref int counter, out string label, out BoxedScore score)
                    {
                        counter += 10;
                        label = "cnt=" + counter;
                        score = new BoxedScore(counter * 2);
                        return counter > 0;
                    }

                    public static int CallExternalOutMethods(string text, string key)
                    {
                        var dict = new Dictionary<string, int> { ["hit"] = 50 };
                        var sum = 0;
                        if (int.TryParse(text, out int parsed))
                            sum += parsed;
                        if (dict.TryGetValue(key, out int found))
                            sum += found;
                        return sum;
                    }

                    private static void InnerRefOut(ref int accum, out BoxedScore score)
                    {
                        accum += 7;
                        score = new BoxedScore(accum + 100);
                    }

                    public static int CallVmWithByRef(int start)
                    {
                        int x = start;
                        InnerRefOut(ref x, out var s);
                        return x * 1000 + s.Points;
                    }

                    public static void MutateThenThrow(ref int value)
                    {
                        value = 777;
                        throw new InvalidOperationException("intentional");
                    }

                    public static int CallMutateThenThrowInVm(int initial)
                    {
                        int v = initial;
                        try { MutateThenThrow(ref v); }
                        catch (InvalidOperationException) { return v; }
                        return -1;
                    }
                }

                [System.Reflection.Obfuscation(Feature = "virtualization", Exclude = true)]
                public static class ExternalByRefCaller
                {
                    public static int InvokeMutateThenThrow(int initial, out string caughtMessage)
                    {
                        int v = initial;
                        caughtMessage = string.Empty;
                        try
                        {
                            Driver.MutateThenThrow(ref v);
                        }
                        catch (InvalidOperationException ex)
                        {
                            caughtMessage = ex.Message;
                        }
                        return v;
                    }
                }
            }
            """;

        var (module, vmType) = await ObfuscateFixtureAsync(
            source,
            profile,
            assertAllVirtualizedInTypes: ["Driver"]);

        if (profile != RuntimeProfile.Default)
            AssertVmTypeHasNoDynamicReflectionCalls(vmType);

        ExecuteInIsolatedContext(module, asm =>
        {
            var driver = asm.GetType("ByRefFixture.Driver", throwOnError: true)!;
            var scoreType = asm.GetType("ByRefFixture.BoxedScore", throwOnError: true)!;
            var pointsField = scoreType.GetField("Points")!;

            object?[] refOutArgs = [15, null, null];
            var ok = (bool)driver.GetMethod("ProcessRefOut")!.Invoke(null, refOutArgs)!;
            ok.ShouldBeTrue();
            ((int)refOutArgs[0]!).ShouldBe(25);
            ((string)refOutArgs[1]!).ShouldBe("cnt=25");
            ((int)pointsField.GetValue(refOutArgs[2]!)!).ShouldBe(50);

            ((int)driver.GetMethod("CallExternalOutMethods")!.Invoke(null, ["123", "hit"])!).ShouldBe(173);
            ((int)driver.GetMethod("CallExternalOutMethods")!.Invoke(null, ["not-a-num", "miss"])!).ShouldBe(0);

            ((int)driver.GetMethod("CallVmWithByRef")!.Invoke(null, [10])!).ShouldBe(17117);
            ((int)driver.GetMethod("CallMutateThenThrowInVm")!.Invoke(null, [5])!).ShouldBe(777);

            var extCaller = asm.GetType("ByRefFixture.ExternalByRefCaller", throwOnError: true)!;
            object?[] extArgs = [5, null];
            ((int)extCaller.GetMethod("InvokeMutateThenThrow")!.Invoke(null, extArgs)!).ShouldBe(777);
            ((string)extArgs[1]!).ShouldBe("intentional");

            object?[] throwArgs = [5];
            var ex = Should.Throw<TargetInvocationException>(() => driver.GetMethod("MutateThenThrow")!.Invoke(null, throwArgs));
            ex.InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("intentional");
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task OutStructFieldOnlyAndEarlyThrowPreservation_ExecuteAccurately_AcrossProfiles(RuntimeProfile profile)
    {
        const string source = """
            using System;

            namespace OutStructFixture
            {
                public struct Point
                {
                    public int X;
                    public int Y;

                    public Point(int x, int y)
                    {
                        X = x;
                        Y = y;
                    }
                }

                public static class Driver
                {
                    public static void MakePoint(out Point p)
                    {
                        p.X = 10;
                        p.Y = 20;
                    }

                    public static int CallMakePointInVm()
                    {
                        MakePoint(out var p);
                        return p.X * 100 + p.Y;
                    }

                    public static void ThrowBeforeOut(out int num, out string label, out Point pt)
                    {
                        if (Environment.TickCount >= int.MinValue)
                            throw new InvalidOperationException("early");
                        num = -1;
                        label = "never";
                        pt = new Point(-1, -1);
                    }

                    public static (int Num, string Label, int X, int Y) CallThrowBeforeOutInVm()
                    {
                        int num = 42;
                        string label = "keep";
                        var pt = new Point(7, 8);
                        try
                        {
                            ThrowBeforeOut(out num, out label, out pt);
                        }
                        catch (InvalidOperationException)
                        {
                            return (num, label, pt.X, pt.Y);
                        }

                        return (-1, "unexpected", -1, -1);
                    }
                }

                [System.Reflection.Obfuscation(Feature = "virtualization", Exclude = true)]
                public static class ExternalCaller
                {
                    public static (int Num, string Label, int X, int Y) CallThrowBeforeOutFromClr()
                    {
                        int num = 42;
                        string label = "keep";
                        var pt = new Point(7, 8);
                        try
                        {
                            Driver.ThrowBeforeOut(out num, out label, out pt);
                        }
                        catch (InvalidOperationException)
                        {
                            return (num, label, pt.X, pt.Y);
                        }

                        return (-1, "unexpected", -1, -1);
                    }
                }
            }
            """;

        var (module, vmType) = await ObfuscateFixtureAsync(
            source,
            profile,
            assertAllVirtualizedInTypes: ["Driver"]);

        if (profile != RuntimeProfile.Default)
            AssertVmTypeHasNoDynamicReflectionCalls(vmType);

        ExecuteInIsolatedContext(module, asm =>
        {
            var driver = asm.GetType("OutStructFixture.Driver", throwOnError: true)!;
            var pointType = asm.GetType("OutStructFixture.Point", throwOnError: true)!;
            var xField = pointType.GetField("X")!;
            var yField = pointType.GetField("Y")!;

            var makePointArgs = new object?[] { null };
            driver.GetMethod("MakePoint")!.Invoke(null, makePointArgs);
            makePointArgs[0].ShouldNotBeNull();
            ((int)xField.GetValue(makePointArgs[0]!)!).ShouldBe(10);
            ((int)yField.GetValue(makePointArgs[0]!)!).ShouldBe(20);

            ((int)driver.GetMethod("CallMakePointInVm")!.Invoke(null, null)!).ShouldBe(1020);
            (((int Num, string Label, int X, int Y))driver.GetMethod("CallThrowBeforeOutInVm")!.Invoke(null, null)!)
                .ShouldBe((42, "keep", 7, 8));

            var extCaller = asm.GetType("OutStructFixture.ExternalCaller", throwOnError: true)!;
            (((int Num, string Label, int X, int Y))extCaller.GetMethod("CallThrowBeforeOutFromClr")!.Invoke(null, null)!)
                .ShouldBe((42, "keep", 7, 8));
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task UnsignedSmallByRefAndLdloca_DoNotSignExtend_AcrossProfiles(RuntimeProfile profile)
    {
        const string source = """
            namespace UnsignedByRefFixture
            {
                public static class Driver
                {
                    public static void MutateUnsigned(ref byte b, ref ushort u, ref char c)
                    {
                        b = 200;
                        u = 50000;
                        c = '\uFFFF';
                    }

                    public static string ViaCallVm()
                    {
                        byte b = 1;
                        ushort u = 2;
                        char c = 'A';
                        MutateUnsigned(ref b, ref u, ref c);
                        return ((int)b).ToString() + ":" + ((int)u).ToString() + ":" + ((int)c).ToString();
                    }

                    public static string ViaLdlocaStind()
                    {
                        byte b = 1;
                        ushort u = 2;
                        char c = 'A';
                        ref byte rb = ref b;
                        ref ushort ru = ref u;
                        ref char rc = ref c;
                        rb = 200;
                        ru = 50000;
                        rc = '\uFFFF';
                        return ((int)b).ToString() + ":" + ((int)u).ToString() + ":" + ((int)c).ToString();
                    }
                }
            }
            """;

        var (module, vmType) = await ObfuscateFixtureAsync(
            source,
            profile,
            assertAllVirtualizedInTypes: ["Driver"]);

        if (profile != RuntimeProfile.Default)
            AssertVmTypeHasNoDynamicReflectionCalls(vmType);

        ExecuteInIsolatedContext(module, asm =>
        {
            var driver = asm.GetType("UnsignedByRefFixture.Driver", throwOnError: true)!;

            var directArgs = new object?[] { (byte)3, (ushort)4, 'Z' };
            driver.GetMethod("MutateUnsigned")!.Invoke(null, directArgs);
            ((byte)directArgs[0]!).ShouldBe((byte)200);
            ((ushort)directArgs[1]!).ShouldBe((ushort)50000);
            ((char)directArgs[2]!).ShouldBe('\uFFFF');

            ((string)driver.GetMethod("ViaCallVm")!.Invoke(null, null)!).ShouldBe("200:50000:65535");
            ((string)driver.GetMethod("ViaLdlocaStind")!.Invoke(null, null)!).ShouldBe("200:50000:65535");
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task ExternalMutateThenThrow_WritesBackByRefAndStructThis_AcrossProfiles(RuntimeProfile profile)
    {
        const string source = """
            using System;

            namespace ExternalThrowWritebackFixture
            {
                [System.Reflection.Obfuscation(Feature = "virtualization", Exclude = true)]
                public struct MutatingStruct
                {
                    public int Value;

                    public MutatingStruct(int value)
                    {
                        Value = value;
                    }

                    public void MutateAndThrow(ref int extra)
                    {
                        Value += 33;
                        extra += 44;
                        throw new InvalidOperationException("struct-throw");
                    }

                    public override string ToString()
                    {
                        Value += 100;
                        throw new InvalidOperationException("constrained-throw");
                    }
                }

                [System.Reflection.Obfuscation(Feature = "virtualization", Exclude = true)]
                public sealed class ThrowCtor
                {
                    public ThrowCtor(ref int value)
                    {
                        value = 999;
                        throw new InvalidOperationException("ctor-throw");
                    }
                }

                [System.Reflection.Obfuscation(Feature = "virtualization", Exclude = true)]
                public static class ExternalOps
                {
                    public static void MutateRefAndThrow(ref int value)
                    {
                        value += 50;
                        throw new InvalidOperationException("static-throw");
                    }
                }

                public static class Driver
                {
                    public static (int X, int MsVal, int Extra, int CsVal, int CtorVal) ExerciseExternalThrows()
                    {
                        int x = 10;
                        try { ExternalOps.MutateRefAndThrow(ref x); }
                        catch (InvalidOperationException) { }

                        var ms = new MutatingStruct(7);
                        int extra = 5;
                        try { ms.MutateAndThrow(ref extra); }
                        catch (InvalidOperationException) { }

                        var cs = new MutatingStruct(11);
                        try { _ = cs.ToString(); }
                        catch (InvalidOperationException) { }

                        int ctorVal = 1;
                        try { _ = new ThrowCtor(ref ctorVal); }
                        catch (InvalidOperationException) { }

                        return (x, ms.Value, extra, cs.Value, ctorVal);
                    }
                }
            }
            """;

        var (module, vmType) = await ObfuscateFixtureAsync(
            source,
            profile,
            assertAllVirtualizedInTypes: ["Driver"]);

        if (profile != RuntimeProfile.Default)
            AssertVmTypeHasNoDynamicReflectionCalls(vmType);

        ExecuteInIsolatedContext(module, asm =>
        {
            var driver = asm.GetType("ExternalThrowWritebackFixture.Driver", throwOnError: true)!;
            var actual = ((int X, int MsVal, int Extra, int CsVal, int CtorVal))driver.GetMethod("ExerciseExternalThrows")!.Invoke(null, null)!;
            actual.ShouldBe((60, 40, 49, 111, 999));
            return null;
        });
    }

    [Fact]
    public async Task PrivateStruct_ReflectionFallbackPaths_DoNotAliasStackOrLocals()
    {
        const string source = """
            using System;

            namespace PrivateStructAliasFixture
            {
                public static class Driver
                {
                    private struct SecretPair
                    {
                        public int A;
                        public int B;
                    }

                    [System.Reflection.Obfuscation(Feature = "virtualization", Exclude = true)]
                    private static void MutateByRef(ref SecretPair pair, int newA)
                    {
                        pair.A = newA;
                    }

                    public static (int OrigA, int UnboxedA, int Copy2A, int StillBoxedA, int OrigB) ExerciseReflectionFallbacks()
                    {
                        var orig = new SecretPair { A = 10, B = 20 };
                        object boxed = orig;
                        MutateByRef(ref orig, 99);

                        var unboxedCopy = (SecretPair)boxed;
                        var copy2 = unboxedCopy;
                        MutateByRef(ref copy2, 777);

                        var stillBoxed = (SecretPair)boxed;
                        return (orig.A, unboxedCopy.A, copy2.A, stillBoxed.A, orig.B);
                    }
                }
            }
            """;

        var (module, vmType) = await ObfuscateFixtureAsync(
            source,
            RuntimeProfile.Default);

        var driverDef = module.Types.Single(t => t.Name == "Driver");
        var runMethod = vmType.FindMethod("Run")!;
        driverDef.FindMethod("ExerciseReflectionFallbacks")!.Body.Instructions
            .Any(i => i.OpCode == OpCodes.Call && i.Operand == runMethod)
            .ShouldBeTrue();
        driverDef.FindMethod("MutateByRef")!.Body.Instructions
            .Any(i => i.OpCode == OpCodes.Call && i.Operand == runMethod)
            .ShouldBeFalse();

        // Ensure box/unbox/call actually went through reflection fallbacks (no static helper emitted for SecretPair).
        vmType.Methods.Any(m => m.Name.String.StartsWith("<db_", StringComparison.Ordinal)).ShouldBeFalse();
        vmType.Methods.Any(m => m.Name.String.StartsWith("<du_", StringComparison.Ordinal)).ShouldBeFalse();
        vmType.Methods.Any(m => m.Name.String.StartsWith("<dm_", StringComparison.Ordinal)).ShouldBeFalse();

        ExecuteInIsolatedContext(module, asm =>
        {
            var driver = asm.GetType("PrivateStructAliasFixture.Driver", throwOnError: true)!;
            var actual = ((int OrigA, int UnboxedA, int Copy2A, int StillBoxedA, int OrigB))driver.GetMethod("ExerciseReflectionFallbacks")!.Invoke(null, null)!;
            actual.ShouldBe((99, 10, 777, 10, 20));
            return null;
        });
    }

    [Fact]
    public async Task ExternalStructsAndUtf8JsonReader_AreHandledSafelyWithoutInvalidProgram()
    {
        // 1. Unresolved external struct newobj: Default falls back to reflection (no <dc_*> helper omitting Box);
        //    NativeAot skips cleanly instead of emitting unverifiable IL.
        const string depSource = """
            namespace MissingStructDep
            {
                public struct MissingPoint
                {
                    public int X;
                    public MissingPoint(int x) { X = x; }
                }
            }
            """;
        const string mainSource = """
            namespace MissingStructApp
            {
                public static class Host
                {
                    public static object BuildMissing() => new MissingStructDep.MissingPoint(42);
                }
            }
            """;

        using (var defModule = VmFixHarness.CompileWithMissingDependency(depSource, mainSource))
        {
            var ctorRef = defModule.Types.Single(t => t.Name == "Host")
                .FindMethod("BuildMissing")!.Body.Instructions
                .Single(i => i.OpCode == OpCodes.Newobj)
                .Operand as IMethod;
            ctorRef.ShouldNotBeNull();
            VmStaticDispatchRules.CanStaticDispatchMethod(ctorRef!, isNewobj: true, defModule).ShouldBeFalse();

            var defCtx = PipelineContext.ForAssembly(defModule, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                RuntimeProfile = RuntimeProfile.Default,
                Virtualization = { Enabled = true }
            });
            var defResult = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
                .ObfuscateAsync(defCtx);
            defResult.Success.ShouldBeTrue(defResult.ErrorMessage);
            var defVm = defModule.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            defVm.Methods.Any(m => m.Name.String.StartsWith("<dc_", StringComparison.Ordinal)).ShouldBeFalse();
        }

        using (var aotModule = VmFixHarness.CompileWithMissingDependency(depSource, mainSource))
        {
            var aotCtx = PipelineContext.ForAssembly(aotModule, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                RuntimeProfile = RuntimeProfile.NativeAot,
                Virtualization = { Enabled = true }
            });
            var aotResult = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
                .ObfuscateAsync(aotCtx);
            aotResult.Success.ShouldBeTrue(aotResult.ErrorMessage);
            aotCtx.SkippedItems.ShouldContain(s =>
                s.ItemName.Contains("BuildMissing", StringComparison.Ordinal) &&
                s.Details == VmSkipReasons.InaccessibleMember);
        }

        // 2. Unresolved BCL struct newobj (Rune without runtime resolver): Default falls back cleanly without
        //    InvalidProgramException (boxes/returns Rune via reflection); NativeAot skips cleanly.
        const string unresolvedRuneSource = """
            using System.Text;

            namespace UnresolvedRuneFixture
            {
                public static class Driver
                {
                    public static object MakeRune() => new Rune('A');
                }
            }
            """;

        using (var defRuneModule = VmFixHarness.Compile(unresolvedRuneSource, OptimizationLevel.Release))
        {
            var ctorRef = defRuneModule.Types.Single(t => t.Name == "Driver")
                .FindMethod("MakeRune")!.Body.Instructions
                .Single(i => i.OpCode == OpCodes.Newobj)
                .Operand as IMethod;
            ctorRef.ShouldNotBeNull();
            VmStaticDispatchRules.CanStaticDispatchMethod(ctorRef!, isNewobj: true, defRuneModule).ShouldBeFalse();

            var defCtx = PipelineContext.ForAssembly(defRuneModule, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                RuntimeProfile = RuntimeProfile.Default,
                Virtualization = { Enabled = true }
            });
            var defResult = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
                .ObfuscateAsync(defCtx);
            defResult.Success.ShouldBeTrue(defResult.ErrorMessage);
            var defVm = defRuneModule.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            defVm.Methods.Any(m => m.Name.String.StartsWith("<dc_", StringComparison.Ordinal)).ShouldBeFalse();

            var boxedRune = ExecuteInIsolatedContext(defRuneModule, asm =>
            {
                var driver = asm.GetType("UnresolvedRuneFixture.Driver", throwOnError: true)!;
                return driver.GetMethod("MakeRune")!.Invoke(null, null);
            });
            boxedRune.ShouldBe(new System.Text.Rune('A'));
        }

        using (var aotRuneModule = VmFixHarness.Compile(unresolvedRuneSource, OptimizationLevel.Release))
        {
            var aotCtx = PipelineContext.ForAssembly(aotRuneModule, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                RuntimeProfile = RuntimeProfile.NativeAot,
                Virtualization = { Enabled = true }
            });
            var aotResult = await new VirtualizationObfuscator(new Mock<ILogger<VirtualizationObfuscator>>().Object)
                .ObfuscateAsync(aotCtx);
            aotResult.Success.ShouldBeTrue(aotResult.ErrorMessage);
            aotCtx.SkippedItems.ShouldContain(s =>
                s.ItemName.Contains("MakeRune", StringComparison.Ordinal) &&
                s.Details == VmSkipReasons.InaccessibleMember);
        }

        // 3. Resolved BCL structs not in KnownFrameworkNonRefStructNames (Rune, Vector3) via IObfuscationService
        //    (which resolves modern runtime assemblies) box and execute cleanly without InvalidProgramException.
        const string bclStructsSource = """
            using System.Numerics;
            using System.Text;

            namespace BclStructsFixture
            {
                public static class Driver
                {
                    private static int Consume(Rune r, Vector3 v) => r.Value + (int)(v.X + v.Y + v.Z);
                    public static int Compute() => Consume(new Rune('A'), new Vector3(1f, 2f, 3f));
                }
            }
            """;

        var tempDir = CoreServicesTestSupport.NewTempDirectory("ObfyTier3Structs");
        try
        {
            var inputDll = CoreServicesTestSupport.CompileLibrary(tempDir, "BclStructsLib", bclStructsSource);
            using var container = CoreServicesTestSupport.BuildContainer();
            var svc = container.Resolve<IObfuscationService>();

            foreach (var profile in new[] { RuntimeProfile.Default, RuntimeProfile.NativeAot })
            {
                var outDll = Path.Combine(tempDir, $"BclStructsLib.{profile}.obf.dll");
                var settings = CoreServicesTestSupport.AllOff();
                settings.RuntimeProfile = profile;
                settings.Virtualization.Enabled = true;

                var res = await svc.ObfuscateAsync(inputDll, outDll, settings);
                res.Success.ShouldBeTrue(res.ErrorMessage);
                res.Statistics.ProtectionsApplied.ShouldBeGreaterThanOrEqualTo(1);

                using (var obfMod = ModuleDefMD.Load(File.ReadAllBytes(outDll)))
                {
                    var vm = obfMod.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
                    if (profile != RuntimeProfile.Default)
                        AssertVmTypeHasNoDynamicReflectionCalls(vm);

                    // Both Rune..ctor and Vector3..ctor static dispatchers must emit OpCodes.Box.
                    var ctors = vm.Methods.Where(m => m.Name.String.StartsWith("<dc_", StringComparison.Ordinal)).ToList();
                    ctors.Count.ShouldBe(2);
                    foreach (var ctorHelper in ctors)
                        ctorHelper.Body.Instructions.Any(i => i.OpCode == OpCodes.Box).ShouldBeTrue();
                }

                var alc = new AssemblyLoadContext("BclStructs_" + Guid.NewGuid().ToString("N"), isCollectible: true);
                try
                {
                    var asm = alc.LoadFromAssemblyPath(outDll);
                    var val = (int)asm.GetType("BclStructsFixture.Driver", throwOnError: true)!
                        .GetMethod("Compute")!.Invoke(null, null)!;
                    val.ShouldBe(71);
                }
                finally
                {
                    alc.Unload();
                }
            }
        }
        finally
        {
            CoreServicesTestSupport.DeleteQuietly(tempDir);
        }

        // 4. System.Text.Json.Utf8JsonReader (non-generic ref struct) is cleanly skipped by VmEncoder even when unresolved.
        const string utf8ReaderSource = """
            using System;
            using System.Text.Json;

            namespace RefStructFixture
            {
                public static class Driver
                {
                    public static bool CheckEmpty()
                    {
                        var reader = new Utf8JsonReader(ReadOnlySpan<byte>.Empty);
                        return reader.TokenType == JsonTokenType.None;
                    }
                }
            }
            """;

        using (var realReaderModule = VmFixHarness.Compile(utf8ReaderSource, OptimizationLevel.Release))
        {
            var checkEmpty = VmFixHarness.Find(realReaderModule, "Driver", "CheckEmpty");
            VmEncoder.TryEncode(checkEmpty, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var reason)
                .ShouldBeFalse();
            reason.ShouldBe(VmSkipReasons.ByRef);
        }

        var unresolvedMod = new ModuleDefUser("UnresolvedRefStructProbe", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        _ = new AssemblyDefUser("UnresolvedRefStructProbe", new Version(1, 0, 0, 0)) { Modules = { unresolvedMod } };
        var jsonAsm = new AssemblyRefUser("System.Text.Json.UnresolvedProbe", new Version(8, 0, 0, 0));
        var utf8ReaderRef = new TypeRefUser(unresolvedMod, "System.Text.Json", "Utf8JsonReader", jsonAsm);
        var readerCtor = new MemberRefUser(unresolvedMod, ".ctor", MethodSig.CreateInstance(unresolvedMod.CorLibTypes.Void), utf8ReaderRef);
        var probeType = new TypeDefUser("Probe", "Holder", unresolvedMod.CorLibTypes.Object.TypeDefOrRef);
        unresolvedMod.Types.Add(probeType);
        var probeMethod = new MethodDefUser(
            "Construct",
            MethodSig.CreateStatic(unresolvedMod.CorLibTypes.Void),
            dnlib.DotNet.MethodImplAttributes.IL,
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        probeMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Newobj, readerCtor));
        probeMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        probeMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        probeType.Methods.Add(probeMethod);

        VmEncoder.TryEncode(probeMethod, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var unresolvedReason)
            .ShouldBeFalse();
        unresolvedReason.ShouldBe(VmSkipReasons.ByRef);
    }

    private static async Task<(ModuleDefMD Module, TypeDef VmType)> ObfuscateFixtureAsync(
        string source,
        RuntimeProfile profile,
        string watermarkId = "",
        string[]? assertAllVirtualizedInTypes = null,
        (string MethodContains, string Reason)[]? expectedSkippedMethods = null)
    {
        var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            Virtualization = { Enabled = true },
            Watermark = { Id = watermarkId }
        };

        var context = PipelineContext.ForAssembly(module, settings);
        var logger = new Mock<ILogger<VirtualizationObfuscator>>().Object;
        var result = await new VirtualizationObfuscator(logger).ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
        if (expectedSkippedMethods is null)
        {
            context.SkippedItems.ShouldBeEmpty();
        }
        else
        {
            context.SkippedItems.Count.ShouldBe(expectedSkippedMethods.Length);
            foreach (var (name, reason) in expectedSkippedMethods)
                context.SkippedItems.ShouldContain(s => s.ItemName.Contains(name) && s.Details == reason);
        }

        if (assertAllVirtualizedInTypes is not null)
        {
            foreach (var typeName in assertAllVirtualizedInTypes)
            {
                var td = module.Types.Single(t => t.Name == typeName);
                foreach (var m in td.Methods.Where(m => m.HasBody && !m.IsConstructor))
                {
                    VmFixHarness.ContainsCode(m, Code.Call).ShouldBeTrue($"Expected stub call in {m.FullName}");
                    m.Body.Instructions.Any(
                        i => i.OpCode == OpCodes.Call && i.Operand is IMethod callee && callee.Name == "Run" && callee.DeclaringType == vmType)
                        .ShouldBeTrue($"{m.FullName} was not stubbed to Obfy.Runtime.Vm.Run");
                }
            }
        }

        return (module, vmType);
    }

    private static Instruction[] GetMainDispatchSwitch(TypeDef vmType)
    {
        var run = vmType.FindMethod("Run")!;
        return run.Body.Instructions
            .Where(i => i.OpCode.Code == Code.Switch && i.Operand is Instruction[])
            .Select(i => (Instruction[])i.Operand!)
            .OrderByDescending(t => t.Length)
            .First();
    }

    private static int[] GetSwitchTargetRelativeIndices(Instruction[] targets)
    {
        var uniqueArms = new Dictionary<Instruction, int>();
        var result = new int[targets.Length];
        for (var i = 0; i < targets.Length; i++)
        {
            if (!uniqueArms.TryGetValue(targets[i], out var armId))
            {
                armId = uniqueArms.Count;
                uniqueArms[targets[i]] = armId;
            }

            result[i] = armId;
        }

        return result;
    }

    private static byte[] ReadUnmaskedOpMap(TypeDef vmType)
    {
        var cctor = vmType.FindStaticConstructor()!;
        var opMapBlob = vmType.FindField("rva_opMap")!.InitialValue!;
        var callInitIdx = cctor.Body.Instructions
            .Select((instr, idx) => (instr, idx))
            .Single(x => x.instr.OpCode == OpCodes.Call && x.instr.Operand is IMethod m && m.Name == "Init")
            .idx;
        var opMapMask = (byte)cctor.Body.Instructions[callInitIdx - 3].GetLdcI4Value();
        var unmasked = new byte[opMapBlob.Length];
        for (var i = 0; i < opMapBlob.Length; i++)
            unmasked[i] = (byte)(opMapBlob[i] ^ (byte)(opMapMask ^ (i * 31)));
        return unmasked;
    }

    private static object? ExecuteInIsolatedContext(ModuleDef module, Func<Assembly, object?> invoke)
    {
        var dir = Path.Combine(Path.GetTempPath(), "obfy-tier3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var outPath = Path.Combine(dir, "TestModule.dll");
            module.Write(outPath);
            var alc = new AssemblyLoadContext("Tier3Exec_" + Guid.NewGuid().ToString("N"), isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(outPath);
                return invoke(asm);
            }
            finally
            {
                alc.Unload();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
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

        var queue = new Queue<TypeDef>();
        queue.Enqueue(vmType);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var nested in current.NestedTypes)
                queue.Enqueue(nested);

            foreach (var method in current.Methods)
            {
                if (!method.HasBody || method.Body is null)
                    continue;

                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.Operand is not IMethod target)
                        continue;

                    var sig = target.DeclaringType?.FullName + "::" + target.Name;
                    forbidden.ShouldNotContain(sig, $"Unexpected dynamic reflection call '{sig}' in NativeAOT VM method {method.FullName}");
                }
            }
        }
    }
}
