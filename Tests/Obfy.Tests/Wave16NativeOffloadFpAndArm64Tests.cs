using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.NativeOffload;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using Xunit;

namespace Obfy.Tests;

public sealed class Wave16NativeOffloadFpAndArm64Tests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("ObfyWave16");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(Microsoft.Extensions.Logging.ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }

    private static async Task<ObfuscationResult> RunObfuscateAsync(
        string inputPath,
        string outputPath,
        ObfySettings settings)
    {
        using var container = BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        return await service.ObfuscateAsync(inputPath, outputPath, settings);
    }

    private static T WithStreamLoadedAssembly<T>(string path, Func<Assembly, T> body)
    {
        var bytes = File.ReadAllBytes(path);
        var alc = new AssemblyLoadContext($"Wave16_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return body(alc.LoadFromStream(ms));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static uint[] ReadWords(byte[] code)
    {
        (code.Length % 4).ShouldBe(0);
        var words = new uint[code.Length / 4];
        for (var i = 0; i < words.Length; i++)
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(i * 4, 4));
        return words;
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                return true;
        }
        return false;
    }

    private const string FloatAndDoubleSource = """
        public static class FpSuite
        {
            public static float FloatAddSubMulDiv(float a, float b, float c) => ((a + b) * c - a) / b;
            public static float FloatNeg(float x) => -x;
            public static float FloatConstPoly(float x) => x * 2.5f - 1.25f + 0.125f;

            public static double DoubleAddSubMulDiv(double a, double b, double c) => ((a + b) * c - a) / b;
            public static double DoubleNeg(double x) => -x;
            public static double DoubleConstPoly(double x) => x * 3.141592653589793d - 2.718281828459045d + 1.4142135623730951d;

            public static double MixedPromotion(float a, double b) => (a + b) * 2.0d - a;

            public static int FloatCompareFlags(float a, float b)
            {
                int r = 0;
                if (a == b) r |= 1;
                if (a != b) r |= 2;
                if (a < b) r |= 4;
                if (a <= b) r |= 8;
                if (a > b) r |= 16;
                if (a >= b) r |= 32;
                return r;
            }

            public static int DoubleCompareFlags(double a, double b)
            {
                int r = 0;
                if (a == b) r |= 1;
                if (a != b) r |= 2;
                if (a < b) r |= 4;
                if (a <= b) r |= 8;
                if (a > b) r |= 16;
                if (a >= b) r |= 32;
                return r;
            }

            public static int FloatCompareExprs(float a, float b)
            {
                int eq = a == b ? 1 : 0;
                int ne = a != b ? 2 : 0;
                int lt = a < b ? 4 : 0;
                int le = a <= b ? 8 : 0;
                int gt = a > b ? 16 : 0;
                int ge = a >= b ? 32 : 0;
                return eq | ne | lt | le | gt | ge;
            }

            public static int DoubleCompareExprs(double a, double b)
            {
                int eq = a == b ? 1 : 0;
                int ne = a != b ? 2 : 0;
                int lt = a < b ? 4 : 0;
                int le = a <= b ? 8 : 0;
                int gt = a > b ? 16 : 0;
                int ge = a >= b ? 32 : 0;
                return eq | ne | lt | le | gt | ge;
            }

            public static float IntToFloat(int x) => x + 0.5f;
            public static double IntToDouble(int x) => x + 0.25d;
            public static float UIntToFloat(uint x) => (float)x + 1.0f;
            public static double UIntToDouble(uint x) => (double)x + 1.0d;
            public static float LongToFloat(long x) => (float)x + 0.5f;
            public static double LongToDouble(long x) => (double)x + 0.25d;
            public static float ULongToFloat(ulong x) => (float)x + 1.0f;
            public static double ULongToDouble(ulong x) => (double)x + 1.0d;

            public static int FloatToInt(float x) => (int)(x + 0.0f);
            public static int DoubleToInt(double x) => (int)(x + 0.0d);
            public static uint FloatToUInt(float x) => (uint)(x + 0.0f);
            public static uint DoubleToUInt(double x) => (uint)(x + 0.0d);
            public static long FloatToLong(float x) => (long)(x + 0.0f);
            public static long DoubleToLong(double x) => (long)(x + 0.0d);
            public static ulong FloatToULong(float x) => (ulong)(x + 0.0f);
            public static ulong DoubleToULong(double x) => (ulong)(x + 0.0d);
            public static double FloatToDouble(float x) => (double)x * 1.5d;
            public static float DoubleToFloat(double x) => (float)(x * 1.5d);

            public static double MixedFourArgs(int a, float b, long c, double d)
                => a * 1.5d + b * 2.5d + c * 0.5d + d * 3.0d;

            public static double MixedSixArgs(int a, float b, long c, double d, float e, int f)
                => a + b * 2.0d + c * 0.25d + d * 3.0d + e * 4.0d + f * 5.0d;

            public static double MixedEightArgs(int a, double b, float c, long d, double e, int f, float g, double h)
                => a + b * 2.0d + c * 3.0d + d * 0.5d + e * 5.0d + f * 6.0d + g * 7.0d + h * 8.0d;

            public static double EightDoubleArgsWithDiv(double a, double b, double c, double d, double e, double f, double g, double h)
                => (a + b + c + d) / (e + f + g + h);

            public static double IntDivReturningDouble(int a, int b) => (double)(a / b) + 0.5d;

            public static double SumSeries(int n, double start, double step)
            {
                double acc = start;
                for (int i = 0; i < n; i++)
                    acc += step * (i + 1);
                return acc;
            }

            // FP rem (fmod) is intentionally rejected by verifier and must stay as managed IL.
            public static float FloatRemRejected(float a, float b) => a % b;
            public static double DoubleRemRejected(double a, double b) => a % b;
        }
        """;

    [Fact]
    public async Task NativeOffload_FloatingPoint_EndToEnd_Arithmetic_Comparisons_Conversions_AndMixedParams()
    {
        var input = CoreServicesTestSupport.CompileLibrary(_dir, "FpSuite", FloatAndDoubleSource);
        var output = Path.Combine(_dir, "FpSuite.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.NativeOffload = true;
        settings.Protection.NativeOffloadAbi = NativeOffloadAbi.All;
        settings.SymbolRenaming.Enabled = false;

        var result = await RunObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        // 35 eligible methods offloaded, 2 FP-rem methods rejected.
        result.Statistics.ProtectionsApplied.ShouldBe(35);
        result.SkippedItems.ShouldContain(s => s.ItemName.Contains("FloatRemRejected", StringComparison.Ordinal));
        result.SkippedItems.ShouldContain(s => s.ItemName.Contains("DoubleRemRejected", StringComparison.Ordinal));

        using (var obfMod = ModuleDefMD.Load(output))
        {
            var t = obfMod.Find("FpSuite", false)!;
            t.FindMethod("FloatAddSubMulDiv")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeTrue();
            t.FindMethod("DoubleAddSubMulDiv")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeTrue();
            t.FindMethod("EightDoubleArgsWithDiv")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeTrue();
            t.FindMethod("MixedEightArgs")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeTrue();
            t.FindMethod("FloatRemRejected")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeFalse();
            t.FindMethod("DoubleRemRejected")!.Body.Instructions.Any(static i => i.OpCode.Code == Code.Calli).ShouldBeFalse();

            // Verify 3-ABI All emits 96-byte masked SHA-256 hash table (Win64 + SysV + Arm64).
            var helper = obfMod.Types.Single(x => x.Name == "<NativeOffload>");
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(96);
        }

        // Verify constant splitting hides plaintext IEEE-754 double constant in emitted code (x64 & ARM64).
        using (var origMod = ModuleDefMD.Load(input))
        {
            var poly = origMod.Find("FpSuite", false)!.FindMethod("DoubleConstPoly")!;
            var piBytes = BitConverter.GetBytes(3.141592653589793d);
            IlToX64Compiler.TryCompile(poly, origMod, NativeAbi.Win64, out var win64Bytes, out _).ShouldBeTrue();
            IlToX64Compiler.TryCompile(poly, origMod, NativeAbi.SysVAmd64, out var sysvBytes, out _).ShouldBeTrue();
            IlToArm64Compiler.TryCompile(poly, origMod, out var arm64Bytes, out _).ShouldBeTrue();
            ContainsSubsequence(win64Bytes, piBytes).ShouldBeFalse();
            ContainsSubsequence(sysvBytes, piBytes).ShouldBeFalse();
            ContainsSubsequence(arm64Bytes, piBytes).ShouldBeFalse();
        }

        var origBytes = File.ReadAllBytes(input);
        var obfBytes = File.ReadAllBytes(output);
        var origAlc = new AssemblyLoadContext($"FpOrig_{Guid.NewGuid():N}", isCollectible: true);
        var obfAlc = new AssemblyLoadContext($"FpObf_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var origMs = new MemoryStream(origBytes, writable: false);
            using var obfMs = new MemoryStream(obfBytes, writable: false);
            var oType = origAlc.LoadFromStream(origMs).GetType("FpSuite")!;
            var nType = obfAlc.LoadFromStream(obfMs).GetType("FpSuite")!;

            if (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
            {
                void AssertBitExact(string name, params object[] args)
                {
                    var expected = oType.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, args);
                    var actual = nType.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, args);
                    if (expected is float ef && actual is float af)
                    {
                        if (float.IsNaN(ef))
                            float.IsNaN(af).ShouldBeTrue($"{name} expected NaN");
                        else
                            BitConverter.SingleToInt32Bits(af).ShouldBe(BitConverter.SingleToInt32Bits(ef),
                                $"Bit mismatch on {name}({string.Join(", ", args)}): actual={af} expected={ef}");
                    }
                    else if (expected is double ed && actual is double ad)
                    {
                        if (double.IsNaN(ed))
                            double.IsNaN(ad).ShouldBeTrue($"{name} expected NaN");
                        else
                            BitConverter.DoubleToInt64Bits(ad).ShouldBe(BitConverter.DoubleToInt64Bits(ed),
                                $"Bit mismatch on {name}({string.Join(", ", args)}): actual={ad} expected={ed}");
                    }
                    else
                    {
                        actual.ShouldBe(expected, $"Mismatch on {name}({string.Join(", ", args)})");
                    }
                }

                // Arithmetic & special values (+0, -0, +Inf, -Inf, NaN)
                AssertBitExact("FloatAddSubMulDiv", 3.5f, 2.0f, -4.25f);
                AssertBitExact("FloatAddSubMulDiv", 1.0f, 0.0f, 2.0f); // -> +Inf
                AssertBitExact("FloatAddSubMulDiv", 0.0f, 0.0f, 0.0f); // -> NaN
                AssertBitExact("FloatNeg", 0.0f);  // -> -0.0f (bit-exact sign bit!)
                AssertBitExact("FloatNeg", -0.0f); // -> +0.0f
                AssertBitExact("FloatNeg", 123.456f);
                AssertBitExact("FloatNeg", float.PositiveInfinity);
                AssertBitExact("FloatConstPoly", -7.5f);

                AssertBitExact("DoubleAddSubMulDiv", 3.5d, 2.0d, -4.25d);
                AssertBitExact("DoubleAddSubMulDiv", -1.0d, 0.0d, 2.0d); // -> -Inf
                AssertBitExact("DoubleAddSubMulDiv", 0.0d, 0.0d, 0.0d);  // -> NaN
                AssertBitExact("DoubleNeg", 0.0d);  // -> -0.0d (bit-exact sign bit!)
                AssertBitExact("DoubleNeg", -0.0d); // -> +0.0d
                AssertBitExact("DoubleNeg", -98765.4321d);
                AssertBitExact("DoubleNeg", double.NegativeInfinity);
                AssertBitExact("DoubleConstPoly", 12.345d);
                AssertBitExact("MixedPromotion", 1.75f, 10.125d);

                // Exhaustive FP comparison & branch matrix including NaN, +/-Inf, +/-0.0
                var floatEdges = new[] { float.NaN, float.NegativeInfinity, -10.5f, -0.0f, 0.0f, 10.5f, float.PositiveInfinity };
                foreach (var a in floatEdges)
                {
                    foreach (var b in floatEdges)
                    {
                        AssertBitExact("FloatCompareFlags", a, b);
                        AssertBitExact("FloatCompareExprs", a, b);
                    }
                }

                var doubleEdges = new[] { double.NaN, double.NegativeInfinity, -10.5d, -0.0d, 0.0d, 10.5d, double.PositiveInfinity };
                foreach (var a in doubleEdges)
                {
                    foreach (var b in doubleEdges)
                    {
                        AssertBitExact("DoubleCompareFlags", a, b);
                        AssertBitExact("DoubleCompareExprs", a, b);
                    }
                }

                // Conversions across signed/unsigned 32/64-bit boundaries
                foreach (var v in new[] { int.MinValue, -42, 0, 42, int.MaxValue })
                {
                    AssertBitExact("IntToFloat", v);
                    AssertBitExact("IntToDouble", v);
                }
                foreach (var v in new[] { 0u, 1u, 0x7FFFFFFFu, 0x80000000u, 0x80000001u, uint.MaxValue })
                {
                    AssertBitExact("UIntToFloat", v);
                    AssertBitExact("UIntToDouble", v);
                }
                foreach (var v in new[] { long.MinValue, -1234567890123L, 0L, 1234567890123L, long.MaxValue })
                {
                    AssertBitExact("LongToFloat", v);
                    AssertBitExact("LongToDouble", v);
                }
                foreach (var v in new[] { 0UL, 1UL, (ulong)long.MaxValue, 0x8000000000000000UL, 0x8000000000000001UL, 0x8000000000000801UL, ulong.MaxValue })
                {
                    AssertBitExact("ULongToFloat", v);
                    AssertBitExact("ULongToDouble", v);
                }

                foreach (var v in new[] { -1234.9f, -1.5f, -0.0f, 0.0f, 1.9f, 123456.75f })
                {
                    AssertBitExact("FloatToInt", v);
                    AssertBitExact("FloatToLong", v);
                    AssertBitExact("FloatToDouble", v);
                }
                foreach (var v in new[] { 0.0f, 42.9f, 3_000_000_000.0f })
                    AssertBitExact("FloatToUInt", v);
                foreach (var v in new[] { 0.0f, 42.9f, 1.0e19f })
                    AssertBitExact("FloatToULong", v);

                foreach (var v in new[] { -987654.9d, -1.5d, -0.0d, 0.0d, 1.9d, 9876543210.75d })
                {
                    AssertBitExact("DoubleToLong", v);
                    AssertBitExact("DoubleToFloat", v);
                }
                foreach (var v in new[] { -12345.9d, 0.0d, 12345.9d })
                    AssertBitExact("DoubleToInt", v);
                foreach (var v in new[] { 0.0d, 42.9d, 3_000_000_000.0d, 4_294_967_295.0d })
                    AssertBitExact("DoubleToUInt", v);
                foreach (var v in new[] { 0.0d, 42.9d, 9_223_372_036_854_774_784.0d, 1.2e19d, 1.8e19d })
                    AssertBitExact("DoubleToULong", v);

                // Mixed int/long/float/double ABI arguments including >4 Win64 stack slots
                AssertBitExact("MixedFourArgs", -7, 1.5f, 1000000L, -2.25d);
                AssertBitExact("MixedSixArgs", 11, -2.5f, -99999L, 4.75d, 8.25f, -13);
                AssertBitExact("MixedEightArgs", 3, 1.25d, -2.5f, 100L, 4.5d, -9, 6.75f, -8.125d);
                AssertBitExact("EightDoubleArgsWithDiv", 1.5d, 2.5d, 3.5d, 4.5d, 0.5d, 1.0d, 1.5d, 2.0d);
                AssertBitExact("SumSeries", 50, 1.25d, 0.375d);

                // Integer div fault guard in method returning double
                AssertBitExact("IntDivReturningDouble", 21, 4);
                var divZero = Should.Throw<TargetInvocationException>(() =>
                    nType.GetMethod("IntDivReturningDouble")!.Invoke(null, [10, 0]));
                divZero.InnerException.ShouldBeOfType<DivideByZeroException>();
                var ovf = Should.Throw<TargetInvocationException>(() =>
                    nType.GetMethod("IntDivReturningDouble")!.Invoke(null, [int.MinValue, -1]));
                ovf.InnerException.ShouldBeOfType<OverflowException>();

                // Rejected FP rem methods remain intact and accurate
                AssertBitExact("FloatRemRejected", 10.5f, 3.0f);
                AssertBitExact("DoubleRemRejected", 10.5d, 3.0d);

                // 500-iteration deterministic PRNG differential fuzzing
                var rng = new Random(0x0BF7_0016);
                var oMix8 = oType.GetMethod("MixedEightArgs")!.CreateDelegate<Func<int, double, float, long, double, int, float, double, double>>();
                var nMix8 = nType.GetMethod("MixedEightArgs")!.CreateDelegate<Func<int, double, float, long, double, int, float, double, double>>();
                var oFp = oType.GetMethod("FloatAddSubMulDiv")!.CreateDelegate<Func<float, float, float, float>>();
                var nFp = nType.GetMethod("FloatAddSubMulDiv")!.CreateDelegate<Func<float, float, float, float>>();
                var oDp = oType.GetMethod("DoubleAddSubMulDiv")!.CreateDelegate<Func<double, double, double, double>>();
                var nDp = nType.GetMethod("DoubleAddSubMulDiv")!.CreateDelegate<Func<double, double, double, double>>();
                for (var i = 0; i < 500; i++)
                {
                    var fa = (float)(rng.NextDouble() * 200.0 - 100.0);
                    var fb = (float)(rng.NextDouble() * 100.0 + 0.5);
                    var fc = (float)(rng.NextDouble() * 200.0 - 100.0);
                    BitConverter.SingleToInt32Bits(nFp(fa, fb, fc)).ShouldBe(BitConverter.SingleToInt32Bits(oFp(fa, fb, fc)));

                    var da = rng.NextDouble() * 2000.0 - 1000.0;
                    var db = rng.NextDouble() * 1000.0 + 0.5;
                    var dc = rng.NextDouble() * 2000.0 - 1000.0;
                    BitConverter.DoubleToInt64Bits(nDp(da, db, dc)).ShouldBe(BitConverter.DoubleToInt64Bits(oDp(da, db, dc)));

                    var a0 = rng.Next(-1000, 1000);
                    var a3 = rng.NextInt64(-100000, 100000);
                    var a5 = rng.Next(-1000, 1000);
                    BitConverter.DoubleToInt64Bits(nMix8(a0, da, fa, a3, db, a5, fb, dc))
                        .ShouldBe(BitConverter.DoubleToInt64Bits(oMix8(a0, da, fa, a3, db, a5, fb, dc)));
                }
            }
        }
        finally
        {
            origAlc.Unload();
            obfAlc.Unload();
        }
    }

    [Fact]
    public void Arm64Assembler_EncodesKnownArmv8InstructionsBitForBit()
    {
        var asm = new Arm64Assembler();
        asm.EmitPrologue(32);

        // Verify exact bit patterns against ARMv8-A Architecture Reference Manual (DDI 0487).
        asm.Movz32(Arm64Reg.X0, 1, 0);
        asm.Movk32(Arm64Reg.X0, 0x1234, 1);
        asm.Add64(Arm64Reg.X0, Arm64Reg.X1, Arm64Reg.X2);
        asm.Sub32(Arm64Reg.X3, Arm64Reg.X4, Arm64Reg.X5);
        asm.Mul64(Arm64Reg.X6, Arm64Reg.X7, Arm64Reg.X9);
        asm.Sdiv32(Arm64Reg.X10, Arm64Reg.X11, Arm64Reg.X12);
        asm.Msub32(Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X12, Arm64Reg.X11);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
        asm.Uxtb(Arm64Reg.X0, Arm64Reg.X0);
        asm.Cmp64(Arm64Reg.X0, Arm64Reg.X1);
        asm.Cset(Arm64Reg.X0, Arm64Cond.EQ);

        // Scalar FP instructions
        asm.LdrS(Arm64FpReg.V0, Arm64Reg.Sp, 8);
        asm.StrD(Arm64FpReg.V1, Arm64Reg.Sp, 16);
        asm.FmovGprToD(Arm64FpReg.V0, Arm64Reg.X0);
        asm.FmovDToGpr(Arm64Reg.X0, Arm64FpReg.V0);
        asm.FaddS(Arm64FpReg.V0, Arm64FpReg.V1, Arm64FpReg.V2);
        asm.FsubD(Arm64FpReg.V0, Arm64FpReg.V1, Arm64FpReg.V2);
        asm.FmulD(Arm64FpReg.V0, Arm64FpReg.V1, Arm64FpReg.V2);
        asm.FdivD(Arm64FpReg.V0, Arm64FpReg.V1, Arm64FpReg.V2);
        asm.FnegD(Arm64FpReg.V0, Arm64FpReg.V0);
        asm.FcmpD(Arm64FpReg.V0, Arm64FpReg.V1);
        asm.FcvtS2D(Arm64FpReg.V0, Arm64FpReg.V0);
        asm.FcvtD2S(Arm64FpReg.V0, Arm64FpReg.V0);
        asm.ScvtfD64(Arm64FpReg.V0, Arm64Reg.X0);
        asm.UcvtfD64(Arm64FpReg.V0, Arm64Reg.X0);
        asm.Fcvtzs64D(Arm64Reg.X0, Arm64FpReg.V0);
        asm.Fcvtzu64D(Arm64Reg.X0, Arm64FpReg.V0);

        // Branch & ADR fixups
        var endLabel = asm.DefineLabel();
        asm.Adr(Arm64Reg.X10, endLabel); // 3 instructions (12 bytes) before endLabel
        asm.BCond(Arm64Cond.GT, endLabel); // 2 instructions (8 bytes) before endLabel
        asm.B(endLabel); // 1 instruction (4 bytes) before endLabel
        asm.MarkLabel(endLabel);

        asm.EmitEpilogue();

        var words = ReadWords(asm.ToArray());
        var i = 0;
        words[i++].ShouldBe(0xA9BF7BFDu); // stp x29, x30, [sp, #-16]!
        words[i++].ShouldBe(0x910003FDu); // mov x29, sp
        words[i++].ShouldBe(0xD10083FFu); // sub sp, sp, #32
        words[i++].ShouldBe(0x52800020u); // movz w0, #1
        words[i++].ShouldBe(0x72A24680u); // movk w0, #0x1234, lsl #16
        words[i++].ShouldBe(0x8B020020u); // add x0, x1, x2
        words[i++].ShouldBe(0x4B050083u); // sub w3, w4, w5
        words[i++].ShouldBe(0x9B097CE6u); // mul x6, x7, x9
        words[i++].ShouldBe(0x1ACC0D6Au); // sdiv w10, w11, w12
        words[i++].ShouldBe(0x1B0CAD4Au); // msub w10, w10, w12, w11
        words[i++].ShouldBe(0x93407C00u); // sxtw x0, w0
        words[i++].ShouldBe(0x53001C00u); // uxtb w0, w0
        words[i++].ShouldBe(0xEB01001Fu); // cmp x0, x1
        words[i++].ShouldBe(0x1A9F17E0u); // cset w0, eq
        words[i++].ShouldBe(0xBD400BE0u); // ldr s0, [sp, #8]
        words[i++].ShouldBe(0xFD000BE1u); // str d1, [sp, #16]
        words[i++].ShouldBe(0x9E670000u); // fmov d0, x0
        words[i++].ShouldBe(0x9E660000u); // fmov x0, d0
        words[i++].ShouldBe(0x1E222820u); // fadd s0, s1, s2
        words[i++].ShouldBe(0x1E623820u); // fsub d0, d1, d2
        words[i++].ShouldBe(0x1E620820u); // fmul d0, d1, d2
        words[i++].ShouldBe(0x1E621820u); // fdiv d0, d1, d2
        words[i++].ShouldBe(0x1E614000u); // fneg d0, d0
        words[i++].ShouldBe(0x1E612000u); // fcmp d0, d1
        words[i++].ShouldBe(0x1E22C000u); // fcvt d0, s0
        words[i++].ShouldBe(0x1E624000u); // fcvt s0, d0
        words[i++].ShouldBe(0x9E620000u); // scvtf d0, x0
        words[i++].ShouldBe(0x9E630000u); // ucvtf d0, x0
        words[i++].ShouldBe(0x9E780000u); // fcvtzs x0, d0
        words[i++].ShouldBe(0x9E790000u); // fcvtzu x0, d0
        words[i++].ShouldBe(0x1000006Au); // adr x10, #+12 (immlo=0, immhi=3)
        words[i++].ShouldBe(0x5400004Cu); // b.gt #+8 (imm19=2, cond=0xC)
        words[i++].ShouldBe(0x14000001u); // b #+4 (imm26=1)
        words[i++].ShouldBe(0x910003BFu); // mov sp, x29
        words[i++].ShouldBe(0xA8C17BFDu); // ldp x29, x30, [sp], #16
        words[i++].ShouldBe(0xD65F03C0u); // ret
        i.ShouldBe(words.Length);

        // Enforce 4096-byte leaf frame guard
        new Arm64Assembler().EmitPrologue(IlToX64Compiler.MaxFrameSize);
        Should.Throw<ArgumentOutOfRangeException>(() => new Arm64Assembler().EmitPrologue(IlToX64Compiler.MaxFrameSize + 16));
    }

    [Fact]
    public void IlToArm64Compiler_CompilesIntFloatDivRemAndSwitchMethods_WithDiversification()
    {
        const string source = """
            public static class Arm64KernelSuite
            {
                public static int Arith32(int a, int b) => unchecked(((a + b) ^ 0x517CC1B7) * 3 - (a & b));
                public static long Arith64(long a, long b) => unchecked((a ^ 0x1122334455667788L) + (b >> 2));
                public static int DivRem(int a, int b) => (a / b) * 7 + (a % b);
                public static double FpOps(float a, double b, int c) => a < b ? (a + b) * c : (b - a) / (c + 1.0d);
                public static int SwitchOp(int sel, int x)
                {
                    switch (sel)
                    {
                        case 0: return x + 11;
                        case 1: return x * 22;
                        case 2: return x ^ 33;
                        case 3: return x - 44;
                        default: return -x;
                    }
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileLibrary(_dir, "Arm64Suite", source);
        using var mod = ModuleDefMD.Load(File.ReadAllBytes(input));
        var type = mod.Find("Arm64KernelSuite", false)!;

        foreach (var m in type.Methods.Where(static m => m.IsStatic && m.HasBody))
        {
            IlToArm64Compiler.TryCompile(m, mod, out var codeA, out var hasDivRem, out var reason).ShouldBeTrue($"{m.Name}: {reason}");
            IlToArm64Compiler.TryCompile(m, mod, out var codeB, out _, out _).ShouldBeTrue();

            hasDivRem.ShouldBe(m.Name == "DivRem");
            (codeA.Length % 4).ShouldBe(0);
            var words = ReadWords(codeA);
            words[0].ShouldBe(0xA9BF7BFDu); // stp x29, x30, [sp, #-16]!
            words[1].ShouldBe(0x910003FDu); // mov x29, sp
            words.ShouldContain(0xD65F03C0u); // ret
            words.ShouldContain(0xA8C17BFDu); // ldp x29, x30, [sp], #16

            // Randomized frame layout, registers, constant splitting, MBA, and switch tables make each compile distinct.
            codeA.ShouldNotBe(codeB);

            if (m.Name == "SwitchOp")
            {
                // Verify ADR + BR x10 (0xD61F0140) jump-table dispatch is present.
                words.ShouldContain(0xD61F0140u);
            }
        }

        // Plaintext constants must not appear verbatim in emitted ARM64 bytes.
        IlToArm64Compiler.TryCompile(type.FindMethod("Arith32")!, mod, out var a32Bytes, out _).ShouldBeTrue();
        IlToArm64Compiler.TryCompile(type.FindMethod("Arith64")!, mod, out var a64Bytes, out _).ShouldBeTrue();
        ContainsSubsequence(a32Bytes, BitConverter.GetBytes(0x517CC1B7)).ShouldBeFalse();
        ContainsSubsequence(a64Bytes, BitConverter.GetBytes(0x1122334455667788L)).ShouldBeFalse();
    }

    [Fact]
    public async Task NativeOffload_Arm64SingleAbi_AndAllThreeAbis_PackingPInvokesAndConfigLoader()
    {
        var loaded = ObfyConfigLoader.LoadFromJson("""
            {
              "level": "Custom",
              "protection": {
                "nativeOffload": true,
                "nativeOffloadAbi": "Arm64"
              }
            }
            """);
        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.Protection.NativeOffloadAbi.ShouldBe(NativeOffloadAbi.Arm64);

        const string source = """
            public static class MultiAbiLeaf
            {
                public static double Mix(int a, double b, float c) => (a + b) * c - 1.5d;
                public static int SwitchTest(int x) => x switch { 0 => 10, 1 => 20, 2 => 30, _ => -1 };
            }
            """;

        var input = CoreServicesTestSupport.CompileLibrary(_dir, "MultiAbiLeaf", source);
        var outAll = Path.Combine(_dir, "MultiAbiLeaf.all.dll");
        var outWin = Path.Combine(_dir, "MultiAbiLeaf.win64.dll");
        var outSysV = Path.Combine(_dir, "MultiAbiLeaf.sysv.dll");
        var outArm64 = Path.Combine(_dir, "MultiAbiLeaf.arm64.dll");

        foreach (var (abi, path) in new[]
        {
            (NativeOffloadAbi.All, outAll),
            (NativeOffloadAbi.Win64, outWin),
            (NativeOffloadAbi.SysVAmd64, outSysV),
            (NativeOffloadAbi.Arm64, outArm64)
        })
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.NativeOffload = true;
            settings.Protection.NativeOffloadAbi = abi;
            settings.SymbolRenaming.Enabled = false;
            var res = await RunObfuscateAsync(input, path, settings);
            res.Success.ShouldBeTrue($"{abi}: {res.ErrorMessage}");
            res.Statistics.ProtectionsApplied.ShouldBe(2);
        }

        int allBlobLen;
        using (var modAll = ModuleDefMD.Load(await File.ReadAllBytesAsync(outAll)))
        {
            var helper = modAll.Types.Single(t => t.Name == "<NativeOffload>");
            allBlobLen = helper.FindField("_blob")!.InitialValue!.Length;
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(96);
            helper.Methods.Any(m => m.Name == "VirtualAlloc").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "FlushInstructionCache").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "mmap").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "sys_icache_invalidate").ShouldBeTrue();
        }

        using (var modWin = ModuleDefMD.Load(await File.ReadAllBytesAsync(outWin)))
        {
            var helper = modWin.Types.Single(t => t.Name == "<NativeOffload>");
            helper.FindField("_blob")!.InitialValue!.Length.ShouldBeLessThan(allBlobLen);
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(32);
            helper.Methods.Any(m => m.Name == "VirtualAlloc").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "FlushInstructionCache").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "mmap").ShouldBeFalse();
            helper.Methods.Any(m => m.Name == "sys_icache_invalidate").ShouldBeFalse();
        }

        using (var modSysV = ModuleDefMD.Load(await File.ReadAllBytesAsync(outSysV)))
        {
            var helper = modSysV.Types.Single(t => t.Name == "<NativeOffload>");
            helper.FindField("_blob")!.InitialValue!.Length.ShouldBeLessThan(allBlobLen);
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(32);
            helper.Methods.Any(m => m.Name == "mmap").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "VirtualAlloc").ShouldBeFalse();
            helper.Methods.Any(m => m.Name == "FlushInstructionCache").ShouldBeFalse();
            helper.Methods.Any(m => m.Name == "sys_icache_invalidate").ShouldBeFalse();
        }

        using (var modArm64 = ModuleDefMD.Load(await File.ReadAllBytesAsync(outArm64)))
        {
            var helper = modArm64.Types.Single(t => t.Name == "<NativeOffload>");
            helper.FindField("_blob")!.InitialValue!.Length.ShouldBeLessThan(allBlobLen);
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(32);
            helper.Methods.Any(m => m.Name == "VirtualAlloc").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "FlushInstructionCache").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "mmap").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "sys_icache_invalidate").ShouldBeTrue();
        }

        // On x64 hosts: All executes accurately and Arm64-only rejects with PlatformNotSupportedException.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            WithStreamLoadedAssembly(outAll, asm =>
            {
                var t = asm.GetType("MultiAbiLeaf")!;
                ((double)t.GetMethod("Mix")!.Invoke(null, [5, 2.5d, 4.0f])!).ShouldBe((5 + 2.5d) * 4.0f - 1.5d);
                ((int)t.GetMethod("SwitchTest")!.Invoke(null, [2])!).ShouldBe(30);
                return 0;
            });

            WithStreamLoadedAssembly(outArm64, asm =>
            {
                var fn = asm.GetType("MultiAbiLeaf")!.GetMethod("Mix")!;
                var ex = Should.Throw<TargetInvocationException>(() => fn.Invoke(null, [5, 2.5d, 4.0f]));
                var ti = ex.InnerException.ShouldBeOfType<TypeInitializationException>();
                ti.InnerException.ShouldBeOfType<PlatformNotSupportedException>();
                return 0;
            });
        }
    }
}
