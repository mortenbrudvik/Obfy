using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Virtualization;
using Shouldly;

namespace Obfy.Tests.Virtualization;

public class VmRuntimeExecuteTests
{
    [Fact]
    public void Run_Add_ReturnsSum()
    {
        var result = EncodeImportInvoke(
            "public static class Lib { public static int Add(int a, int b) => a + b; }",
            "Lib", "Add", 2, 3);
        result.ShouldBe(5);
    }

    [Fact]
    public void Run_Ldstr_ReturnsString()
    {
        EncodeImportInvoke(
            "public static class Lib { public static string Hi() => \"hi\"; }",
            "Lib", "Hi").ShouldBe("hi");
    }

    [Fact]
    public void Run_SignedAndUnsignedBranches()
    {
        EncodeImportInvoke("public static class Lib { public static int Pick(int a, int b) => a < b ? 1 : 0; }",
            "Lib", "Pick", 1, 2).ShouldBe(1);
    }

    [Fact]
    public void Run_UnsignedCompare()
    {
        EncodeImportInvoke(
            "public static class Lib { public static int UnGt(uint a, uint b) => a > b ? 1 : 0; }",
            "Lib", "UnGt", 0u, uint.MaxValue).ShouldBe(0);
    }

    [Fact]
    public void Run_BoolReturn_DoesNotThrow()
    {
        EncodeImportInvoke("public static class Lib { public static bool Gt(int a, int b) => a > b; }",
            "Lib", "Gt", 3, 1).ShouldBe(true);
    }

    [Fact]
    public void Run_UintReturn_DoesNotThrow()
    {
        EncodeImportInvoke("public static class Lib { public static uint Id(uint x) => x; }",
            "Lib", "Id", 7u).ShouldBe(7u);
    }

    [Fact]
    public void Run_CharReturn_DoesNotThrow()
    {
        EncodeImportInvoke("public static class Lib { public static char Id(char c) => c; }",
            "Lib", "Id", 'A').ShouldBe('A');
    }

    [Fact]
    public void Run_UlongReturn_DoesNotThrow()
    {
        EncodeImportInvoke("public static class Lib { public static ulong Id(ulong x) => x; }",
            "Lib", "Id", 9UL).ShouldBe(9UL);
    }

    [Fact]
    public void Run_LongAdd_ReturnsSum()
    {
        EncodeImportInvoke(
            "public static class Lib { public static long Add(long a, long b) => a + b; }",
            "Lib", "Add", 10L, 20L).ShouldBe(30L);
    }

    [Fact]
    public void Run_DoubleMul_ReturnsProduct()
    {
        EncodeImportInvoke(
            "public static class Lib { public static double Mul(double a, double b) => a * b; }",
            "Lib", "Mul", 1.5d, 4d).ShouldBe(6d);
    }

    [Fact]
    public void Run_LdlocStloc_Temp()
    {
        EncodeImportInvoke(
            "public static class Lib { public static int Scale(int a, int b) { int x = a + 1; return x * b; } }",
            "Lib", "Scale", 2, 3).ShouldBe(9);
    }

    [Fact]
    public void Run_BrtrueBrfalse_IfZero()
    {
        EncodeImportInvoke(
            "public static class Lib { public static int IfZero(int a) { if (a == 0) return 1; return 0; } }",
            "Lib", "IfZero", new object[] { 0 }, OptimizationLevel.Release).ShouldBe(1);
        EncodeImportInvoke(
            "public static class Lib { public static int IfZero(int a) { if (a == 0) return 1; return 0; } }",
            "Lib", "IfZero", new object[] { 4 }, OptimizationLevel.Release).ShouldBe(0);
    }

    [Fact]
    public void Run_NewobjAndInstanceField()
    {
        const string src = """
            public class Box {
                public int N;
                public static int Go(int n) { var b = new Box(); b.N = n; return b.N; }
            }
            """;
        EncodeImportInvoke(src, "Box", "Go", 9).ShouldBe(9);
    }

    [Fact]
    public void Run_Callvirt_UsesVirtualDispatch()
    {
        const string src = """
            public class A { public virtual int V() => 1; }
            public class B : A { public override int V() => 2; }
            public static class Lib { public static int Hit(A a) => a.V(); }
            """;
        EncodeImportInvoke(src, "Lib", "Hit", assembly =>
        {
            var instance = VmExecuteHarness.CreateInstance(assembly, "B");
            var hit = VmExecuteHarness.GetType(assembly, "Lib").GetMethod("Hit")
                ?? throw new InvalidOperationException("Method 'Lib.Hit' was not found.");
            return hit.Invoke(null, new[] { instance });
        }).ShouldBe(2);
    }

    [Fact]
    public void Run_IsString_UsesCgtUnOnRefs()
    {
        const string src = "public static class Lib { public static bool IsStr(object o) => o is string; }";
        EncodeImportInvoke(src, "Lib", "IsStr", "hi").ShouldBe(true);
        EncodeImportInvoke(src, "Lib", "IsStr", new object()).ShouldBe(false);
        EncodeImportInvoke(src, "Lib", "IsStr", new object[] { null! }).ShouldBe(false);
    }

    [Fact]
    public void Run_NotNullExpression_ReturnsTrueForObject()
    {
        const string src = "public static class Lib { public static bool NotNull(object o) => o != null; }";
        EncodeImportInvoke(src, "Lib", "NotNull", "x").ShouldBe(true);
        EncodeImportInvoke(src, "Lib", "NotNull", new object[] { null! }).ShouldBe(false);
    }

    [Fact]
    public void Run_BaseCall_IsNotEncoded()
    {
        const string src = """
            public class A { public virtual int V() => 1; }
            public class B : A { public override int V() => base.V() + 1; }
            """;
        var dir = Path.Combine(Path.GetTempPath(), "obfy-vm-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToAssembly(src, dir, "VmExecLib", OptimizationLevel.Debug);
            using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
            var method = FindMethod(module, "B", "V");
            VmEncoder.TryEncode(method, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var skipReason)
                .ShouldBeFalse();
            skipReason.ShouldBe(VmSkipReasons.VirtualBaseCall);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Run_NullInstanceCall_ThrowsNullReferenceException()
    {
        const string src = "public static class Lib { public static int Len(string s) => s.Length; }";
        Should.Throw<NullReferenceException>(() =>
            EncodeImportInvoke(src, "Lib", "Len", new object[] { null! }));
    }

    [Fact]
    public void Run_NullArrayLength_ThrowsNullReferenceException()
    {
        const string src = "public static class Lib { public static int Len(int[] a) => a.Length; }";
        Should.Throw<NullReferenceException>(() =>
            EncodeImportInvoke(src, "Lib", "Len", new object[] { null! }));
    }

    [Fact]
    public void Run_Ldstr_InternsEqualLiterals()
    {
        const string src = """
            public static class Lib {
                public static bool Same() {
                    object a = "hi";
                    object b = "hi";
                    return a == b;
                }
            }
            """;
        EncodeImportInvoke(src, "Lib", "Same").ShouldBe(true);
    }

    [Fact]
    public void Run_FloatAdd_ReturnsSum()
    {
        EncodeImportInvoke(
            "public static class Lib { public static float Add(float a, float b) => a + b; }",
            "Lib", "Add", 1.5f, 2.5f).ShouldBe(4f);
    }

    [Fact]
    public void Run_BitwiseAndShiftNot()
    {
        EncodeImportInvoke(
            "public static class Lib { public static int And(int a, int b) => a & b; }",
            "Lib", "And", 6, 3).ShouldBe(2);
        EncodeImportInvoke(
            "public static class Lib { public static int Not(int a) => ~a; }",
            "Lib", "Not", 0).ShouldBe(-1);
        EncodeImportInvoke(
            "public static class Lib { public static int Shl(int a, int n) => a << n; }",
            "Lib", "Shl", 1, 3).ShouldBe(8);
    }

    [Fact]
    public void Run_VoidReturn_SetsStaticField()
    {
        const string src = """
            public static class Lib {
                public static int N;
                public static void Set(int n) { N = n; }
            }
            """;
        EncodeImportInvoke(src, "Lib", "Set", assembly =>
        {
            var type = VmExecuteHarness.GetType(assembly, "Lib");
            var set = type.GetMethod("Set")
                ?? throw new InvalidOperationException("Method 'Lib.Set' was not found.");
            set.Invoke(null, new object[] { 5 });
            return type.GetField("N")!.GetValue(null);
        }).ShouldBe(5);
    }

    [Fact]
    public void Run_CastclassAndIsinst()
    {
        const string src = """
            public class Box {}
            public static class Lib {
                public static Box AsBox(object o) => o as Box;
                public static Box Cast(object o) => (Box)o;
            }
            """;
        EncodeImportInvoke(src, "Lib", "AsBox", assembly =>
        {
            var box = VmExecuteHarness.CreateInstance(assembly, "Box");
            var asBox = VmExecuteHarness.GetType(assembly, "Lib").GetMethod("AsBox")
                ?? throw new InvalidOperationException("Method 'Lib.AsBox' was not found.");
            asBox.Invoke(null, new[] { box }).ShouldBe(box);
            asBox.Invoke(null, new object[] { "x" }).ShouldBeNull();
            var cast = VmExecuteHarness.GetType(assembly, "Lib").GetMethod("Cast")
                ?? throw new InvalidOperationException("Method 'Lib.Cast' was not found.");
            Should.Throw<TargetInvocationException>(() => cast.Invoke(null, new object[] { "x" }))
                .InnerException.ShouldBeOfType<InvalidCastException>();
            return 1;
        }).ShouldBe(1);
    }

    [Fact]
    public void Run_StringArray_RoundTrip()
    {
        const string src = """
            public static class Lib {
                public static string Go() {
                    var a = new string[1];
                    a[0] = "x";
                    return a[0];
                }
            }
            """;
        EncodeImportInvoke(src, "Lib", "Go").ShouldBe("x");
    }

    [Fact]
    public void Run_StaticField_GetSet()
    {
        EncodeImportInvoke(
            "public static class Lib { public static int N; public static int Go(int n) { N = n; return N; } }",
            "Lib", "Go", 11).ShouldBe(11);
    }

    [Fact]
    public void Run_BoxEnum_ReturnsColorRed()
    {
        const string src = """
            public enum Color { Red = 1 }
            public static class Lib { public static object BoxEnum() => Color.Red; }
            """;
        AssertEnum(EncodeImportInvoke(src, "Lib", "BoxEnum"), "Color", "Red", 1);
    }

    [Fact]
    public void Run_EnumReturn_IsNotVirtualized()
    {
        const string src = """
            public enum Color { Red = 1 }
            public enum Small : byte { Red = 2 }
            public static class Lib {
                public static Color Get() => Color.Red;
                public static Small GetSmall() => Small.Red;
            }
            """;
        var dir = Path.Combine(Path.GetTempPath(), "obfy-vm-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToAssembly(src, dir, "VmExecLib", OptimizationLevel.Debug);
            using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
            foreach (var name in new[] { "Get", "GetSmall" })
            {
                var method = FindMethod(module, "Lib", name);
                VmEncoder.TryEncode(method, new Dictionary<MethodDef, int>(), new VmMemberTables(), out _, out var skipReason)
                    .ShouldBeFalse();
                skipReason.ShouldBe(VmSkipReasons.NonPrimitiveValuetype);
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Run_InstanceAndStaticEnumFields_RoundTrip()
    {
        const string src = """
            public enum Status { Open = 2 }
            public class Holder {
                public Status Inst;
                public static Status Stat;
                public static object InstanceGo() { var h = new Holder(); h.Inst = Status.Open; return h.Inst; }
                public static object StaticGo() { Stat = Status.Open; return Stat; }
            }
            """;
        AssertEnum(EncodeImportInvoke(src, "Holder", "InstanceGo"), "Status", "Open", 2);
        AssertEnum(EncodeImportInvoke(src, "Holder", "StaticGo"), "Status", "Open", 2);
    }

    [Fact]
    public void Run_CallEnum_PassesToNonVirtualizedCallee()
    {
        const string src = """
            public enum Color { Red = 1 }
            public static class Lib {
                public static int Take(Color c) => (int)c;
                public static int CallEnum() => Take(Color.Red);
            }
            """;
        EncodeImportInvoke(src, "Lib", "CallEnum").ShouldBe(1);
    }

    [Fact]
    public void Run_Call_NonVirtualizedHelper()
    {
        EncodeImportInvoke(
            "public static class Lib { public static string Join(string a, string b) => string.Concat(a, b); }",
            "Lib", "Join", "ab", "cd").ShouldBe("abcd");
    }

    [Fact]
    public void Run_InstanceThis_GetN()
    {
        const string src = """
            public class Box {
                public int N;
                public int GetN() => N;
            }
            """;
        EncodeImportInvoke(src, "Box", "GetN", assembly =>
        {
            var boxType = VmExecuteHarness.GetType(assembly, "Box");
            var instance = VmExecuteHarness.CreateInstance(assembly, "Box");
            boxType.GetField("N")!.SetValue(instance, 4);
            var getN = boxType.GetMethod("GetN")
                ?? throw new InvalidOperationException("Method 'Box.GetN' was not found.");
            return getN.Invoke(instance, null);
        }).ShouldBe(4);
    }

    [Fact]
    public void Run_CallVm_StaticACallsStaticB()
    {
        const string src = """
            public static class Lib {
                public static int Inner(int x) => x + 1;
                public static int Outer(int x) => Inner(x) * 2;
            }
            """;
        EncodeImportInvokeBoth(src, "Lib", "Outer", poisonCalleeStub: false, 3).ShouldBe(8);
    }

    [Fact]
    public void Run_CallVm_DoesNotEnterStubForCallee()
    {
        const string src = """
            public static class Lib {
                public static int Inner(int x) => x + 1;
                public static int Outer(int x) => Inner(x) * 2;
            }
            """;
        EncodeImportInvokeBoth(src, "Lib", "Outer", poisonCalleeStub: true, 3).ShouldBe(8);
    }

    [Fact]
    public void Run_CallVm_ApplyThenStillMultiplies()
    {
        const string src = """
            public static class Lib {
                public static int Inner(int x) => x + 1;
                public static int Outer(int x) => Inner(x) * 2;
            }
            """;
        EncodeImportInvokeBoth(src, "Lib", "Outer", poisonCalleeStub: false, applySeed: true, 3)
            .ShouldBe(8);
    }

    [Fact]
    public void Run_ArrayBoxCastThrow()
    {
        const string src = """
            public static class Lib {
                public static int Go() {
                    var a = new int[2];
                    a[1] = 4;
                    object o = 5;
                    int n = (int)o;
                    return a[1] + n;
                }
            }
            """;
        EncodeImportInvoke(src, "Lib", "Go").ShouldBe(9);
    }

    [Fact]
    public void Run_BoxedIntInObjectArgument_ToStringAndReferenceEquals()
    {
        EncodeImportInvoke(
            "public static class Lib { public static string Show(object o) => o.ToString(); }",
            "Lib", "Show", 42).ShouldBe("42");

        object left = 42;
        object right = 42;
        EncodeImportInvoke(
            "public static class Lib { public static bool Same(object a, object b) => a == b; }",
            "Lib", "Same", left, right).ShouldBe(false);
        EncodeImportInvoke(
            "public static class Lib { public static bool Same(object a, object b) => a == b; }",
            "Lib", "Same", left, left).ShouldBe(true);
    }

    [Fact]
    public void Run_BoxedIntInObjectFieldArrayAndCall_ToString()
    {
        const string src = """
            public class Holder { public object Value; }
            public static class Lib {
                public static string FromField() {
                    var box = new Holder();
                    box.Value = 42;
                    return box.Value.ToString();
                }
                public static string FromArray() {
                    object[] items = new object[1];
                    items[0] = 42;
                    return items[0].ToString();
                }
                public static string FromCall() {
                    object o = System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue((object)42);
                    return o.ToString();
                }
            }
            """;
        EncodeImportInvoke(src, "Lib", "FromField").ShouldBe("42");
        EncodeImportInvoke(src, "Lib", "FromArray").ShouldBe("42");
        EncodeImportInvoke(src, "Lib", "FromCall").ShouldBe("42");
    }

    [Fact]
    public void Run_ConvU4_FromFloat_KeepsUnsignedRange()
    {
        EncodeImportInvoke(
            "public static class Lib { public static uint Wide() => (uint)3_000_000_000f; }",
            "Lib", "Wide").ShouldBe(3_000_000_000u);
    }

    [Fact]
    public void Run_CovariantArrayStore_ThrowsArrayTypeMismatchException()
    {
        const string src = """
            public static class Lib {
                public static int Go() {
                    string[] values = new string[1];
                    object[] boxed = values;
                    boxed[0] = new object();
                    return 1;
                }
            }
            """;
        Should.Throw<ArrayTypeMismatchException>(() => EncodeImportInvoke(src, "Lib", "Go"));
    }

    [Fact]
    public void Run_NewarrNegativeLength_ThrowsOverflowException()
    {
        const string src = """
            public static class Lib {
                public static int Go(int n) {
                    var a = new int[n];
                    return a.Length;
                }
            }
            """;
        Should.Throw<OverflowException>(() => EncodeImportInvoke(src, "Lib", "Go", -1));
    }

    [Fact]
    public void Run_CalledMethodException_KeepsCallerFrames()
    {
        const string src = """
            public static class Lib {
                public static int Boom() => int.Parse("nope");
            }
            """;
        var ex = Should.Throw<FormatException>(() => EncodeImportInvoke(src, "Lib", "Boom"));
        ex.StackTrace.ShouldNotBeNull();
        ex.StackTrace!.ShouldContain("Parse");
    }

    [Fact]
    public void Run_Throw_Propagates()
    {
        const string src = "public static class Lib { public static int Boom() { throw new System.InvalidOperationException(\"x\"); } }";
        Should.Throw<InvalidOperationException>(() => EncodeImportInvoke(src, "Lib", "Boom"))
            .Message.ShouldBe("x");
    }

    [Fact]
    public void Apply_ThenRun_StillAdds()
    {
        EncodeImportInvoke(
            "public static class Lib { public static int Add(int a, int b) => a + b; }",
            "Lib", "Add", new object[] { 2, 3 }, OptimizationLevel.Debug, invoke: null, applySeed: true)
            .ShouldBe(5);
    }

    [Fact]
    public void Apply_ThenRun_StillReturnsHi()
    {
        EncodeImportInvoke(
            "public static class Lib { public static string Hi() => \"hi\"; }",
            "Lib", "Hi", Array.Empty<object>(), OptimizationLevel.Debug, invoke: null, applySeed: true)
            .ShouldBe("hi");
    }

    [Fact]
    public void Apply_ThenRun_StillBranches()
    {
        EncodeImportInvoke(
            "public static class Lib { public static int Pick(int a, int b) => a < b ? 1 : 0; }",
            "Lib", "Pick", new object[] { 1, 2 }, OptimizationLevel.Debug, invoke: null, applySeed: true)
            .ShouldBe(1);
    }

    private static object? EncodeImportInvoke(
        string source,
        string typeName,
        string methodName,
        params object[] args) =>
        EncodeImportInvoke(source, typeName, methodName, args, OptimizationLevel.Debug, invoke: null);

    private static object? EncodeImportInvoke(
        string source,
        string typeName,
        string methodName,
        object[] args,
        OptimizationLevel optimization) =>
        EncodeImportInvoke(source, typeName, methodName, args, optimization, invoke: null);

    private static object? EncodeImportInvoke(
        string source,
        string typeName,
        string methodName,
        Func<Assembly, object?> invoke) =>
        EncodeImportInvoke(source, typeName, methodName, Array.Empty<object>(), OptimizationLevel.Debug, invoke);

    private static object? EncodeImportInvoke(
        string source,
        string typeName,
        string methodName,
        object[] args,
        OptimizationLevel optimization,
        Func<Assembly, object?>? invoke) =>
        EncodeImportInvoke(source, typeName, methodName, args, optimization, invoke, applySeed: false);

    private static object? EncodeImportInvoke(
        string source,
        string typeName,
        string methodName,
        object[] args,
        OptimizationLevel optimization,
        Func<Assembly, object?>? invoke,
        bool applySeed)
    {
        var dir = Path.Combine(Path.GetTempPath(), "obfy-vm-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToAssembly(source, dir, "VmExecLib", optimization);
            using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
            var method = FindMethod(module, typeName, methodName);
            var tables = new VmMemberTables();
            VmEncoder.TryEncode(
                    method, new Dictionary<MethodDef, int>(), tables,
                    out var code, out _, out _, out var ehClauses, out var skipReason)
                .ShouldBeTrue($"expected encode to succeed, skipReason={skipReason}");
            skipReason.ShouldBeNull();

            var identity = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            var opMap = identity;
            var xorKey = new byte[8];
            var poolKey = new byte[32];
            byte poolKeyMask = 0;
            if (applySeed)
            {
                var seed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
                opMap = VmSeed.CreateOpMap(seed);
                xorKey = VmSeed.CreateXorKey(seed);
                poolKey = VmSeed.CreatePoolKey(seed);
                poolKeyMask = VmSeed.CreatePoolKeyMask(seed);
                opMap.SequenceEqual(identity).ShouldBeFalse();
                xorKey.SequenceEqual(new byte[8]).ShouldBeFalse();
            }

            var strPoolBlob = VmSeed.EncryptStringPool(tables.StringPool, poolKey);
            var constPoolBlob = VmSeed.EncryptConstantPool(tables.ConstantPool, poolKey);
            var (ehStarts, ehTable) = VmEncoder.PackEhTables(
                [new EncodedMethod(method, code, 0, 0, ehClauses)]);
            VmSeed.Apply(code, opMap, xorKey);

            var retType = method.MethodSig.RetType.ToTypeDefOrRef();
            var argumentTypes = method.Parameters.Select(p => p.Type.ToTypeDefOrRef()).ToArray();
            var context = PipelineContext.ForAssembly(module, new ObfySettings());
            var vmType = VmImporter.Import(
                context,
                code,
                starts: new[] { 0 },
                opMap: opMap,
                xorKey: xorKey,
                methods: tables.Methods,
                fields: tables.Fields,
                types: tables.Types,
                returnTypes: new[] { retType },
                argumentTypes: argumentTypes,
                argumentCounts: new[] { method.Parameters.Count },
                strPoolBlob: strPoolBlob,
                constPoolBlob: constPoolBlob,
                poolKey: poolKey,
                poolKeyMask: poolKeyMask,
                ehStarts: ehStarts,
                ehTable: ehTable);
            var run = vmType.FindMethod("Run");
            run.ShouldNotBeNull();
            VmImporter.WriteStub(method, run!, id: 0);
            if (invoke is not null)
                return VmExecuteHarness.Invoke(module, invoke);
            return VmExecuteHarness.Invoke(module, typeName, methodName, args);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static object? EncodeImportInvokeBoth(
        string source,
        string typeName,
        string entryMethod,
        bool poisonCalleeStub,
        params object[] args) =>
        EncodeImportInvokeBoth(source, typeName, entryMethod, poisonCalleeStub, applySeed: false, args);

    private static object? EncodeImportInvokeBoth(
        string source,
        string typeName,
        string entryMethod,
        bool poisonCalleeStub,
        bool applySeed,
        params object[] args)
    {
        var dir = Path.Combine(Path.GetTempPath(), "obfy-vm-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToAssembly(source, dir, "VmExecLib", OptimizationLevel.Debug);
            using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
            var type = module.Types.FirstOrDefault(t => t.Name == typeName);
            type.ShouldNotBeNull($"type '{typeName}' was not found");
            var selected = VmEncoder.Select(type!.Methods, maxMethods: 256);
            selected.Count.ShouldBeGreaterThanOrEqualTo(2);

            var ids = new Dictionary<MethodDef, int>();
            for (var i = 0; i < selected.Count; i++)
                ids[selected[i]] = i;

            var tables = new VmMemberTables();
            var encoded = new List<EncodedMethod>(selected.Count);
            var blobs = new byte[selected.Count][];
            var starts = new int[selected.Count];
            var returnTypes = new ITypeDefOrRef[selected.Count];
            var offset = 0;
            for (var i = 0; i < selected.Count; i++)
            {
                VmEncoder.TryEncode(
                        selected[i], ids, tables,
                        out blobs[i], out var localCount, out var maxStack, out var ehClauses, out var skipReason)
                    .ShouldBeTrue($"expected encode of '{selected[i].Name}' to succeed, skipReason={skipReason}");
                skipReason.ShouldBeNull();
                encoded.Add(new EncodedMethod(selected[i], blobs[i], localCount, maxStack, ehClauses));
                starts[i] = offset;
                offset += blobs[i].Length;
                returnTypes[i] = selected[i].MethodSig.RetType.ToTypeDefOrRef();
            }

            var entryIndex = -1;
            for (var i = 0; i < selected.Count; i++)
            {
                if (selected[i].Name == entryMethod)
                    entryIndex = i;
            }

            entryIndex.ShouldBeGreaterThanOrEqualTo(0, $"entry method '{entryMethod}' was not selected");
            blobs[entryIndex].ShouldContain((byte)VmOp.CallVm);

            var code = new byte[offset];
            offset = 0;
            for (var i = 0; i < blobs.Length; i++)
            {
                Buffer.BlockCopy(blobs[i], 0, code, offset, blobs[i].Length);
                offset += blobs[i].Length;
            }

            var identity = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            var opMap = identity;
            var xorKey = new byte[8];
            var poolKey = new byte[32];
            byte poolKeyMask = 0;
            if (applySeed)
            {
                var seed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
                opMap = VmSeed.CreateOpMap(seed);
                xorKey = VmSeed.CreateXorKey(seed);
                poolKey = VmSeed.CreatePoolKey(seed);
                poolKeyMask = VmSeed.CreatePoolKeyMask(seed);
                opMap.SequenceEqual(identity).ShouldBeFalse();
                xorKey.SequenceEqual(new byte[8]).ShouldBeFalse();
            }

            var strPoolBlob = VmSeed.EncryptStringPool(tables.StringPool, poolKey);
            var constPoolBlob = VmSeed.EncryptConstantPool(tables.ConstantPool, poolKey);
            var (ehStarts, ehTable) = VmEncoder.PackEhTables(encoded);
            VmSeed.Apply(code, starts, opMap, xorKey);

            var argumentCounts = new int[selected.Count];
            var argumentTypes = new List<ITypeDefOrRef>();
            for (var i = 0; i < selected.Count; i++)
            {
                argumentCounts[i] = selected[i].Parameters.Count;
                foreach (var parameter in selected[i].Parameters)
                    argumentTypes.Add(parameter.Type.ToTypeDefOrRef());
            }

            var context = PipelineContext.ForAssembly(module, new ObfySettings());
            var vmType = VmImporter.Import(
                context,
                code,
                starts,
                opMap: opMap,
                xorKey: xorKey,
                methods: tables.Methods,
                fields: tables.Fields,
                types: tables.Types,
                returnTypes: returnTypes,
                argumentTypes: argumentTypes,
                argumentCounts: argumentCounts,
                strPoolBlob: strPoolBlob,
                constPoolBlob: constPoolBlob,
                poolKey: poolKey,
                poolKeyMask: poolKeyMask,
                ehStarts: ehStarts,
                ehTable: ehTable);
            var run = vmType.FindMethod("Run");
            run.ShouldNotBeNull();
            for (var i = 0; i < selected.Count; i++)
                VmImporter.WriteStub(selected[i], run!, id: i);

            if (poisonCalleeStub)
            {
                foreach (var method in selected)
                {
                    if (method.Name != entryMethod)
                        ReplaceStubWithThrow(method);
                }
            }

            return VmExecuteHarness.Invoke(module, typeName, entryMethod, args);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static void ReplaceStubWithThrow(MethodDef method)
    {
        var module = method.Module
            ?? throw new InvalidOperationException("Poison stub method has no module.");
        var ex = new TypeRefUser(module, "System", "InvalidOperationException", module.CorLibTypes.AssemblyRef);
        var ctor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String),
            ex);
        var body = new CilBody { MaxStack = 8 };
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Inner stub invoked"));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));
        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static void AssertEnum(object? value, string typeName, string name, int underlying)
    {
        value.ShouldNotBeNull();
        value!.GetType().Name.ShouldBe(typeName);
        value.ToString().ShouldBe(name);
        Convert.ToInt32(value).ShouldBe(underlying);
        value.ShouldBe(Enum.ToObject(value.GetType(), underlying));
    }

    private static MethodDef FindMethod(ModuleDef module, string typeName, string methodName)
    {
        var type = module.Types.FirstOrDefault(t => t.Name == typeName);
        type.ShouldNotBeNull($"type '{typeName}' was not found");
        var method = type!.FindMethod(methodName);
        method.ShouldNotBeNull($"method '{typeName}.{methodName}' was not found");
        return method!;
    }

    private static string CompileToAssembly(
        string source, string dir, string assemblyName, OptimizationLevel optimization)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization));

        var path = Path.Combine(dir, assemblyName + ".dll");
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }
}
