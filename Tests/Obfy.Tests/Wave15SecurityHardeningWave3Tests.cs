using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.NativeOffload;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Core.Virtualization;
using Obfy.Tests.CoreServices;
using Shouldly;
using Xunit;

namespace Obfy.Tests;

public sealed class Wave15SecurityHardeningWave3Tests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave15-w3");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
            dir = dir.Parent;
        dir.ShouldNotBeNull("Could not locate Obfy.sln above test output directory.");
        return dir!.FullName;
    }

    private static T WithLoadedAssembly<T>(string path, Func<Assembly, T> action)
    {
        var bytes = File.ReadAllBytes(path);
        var alc = new AssemblyLoadContext($"wave15-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return action(alc.LoadFromStream(ms));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void WithLoadedAssembly(string path, Action<Assembly> action) =>
        WithLoadedAssembly(path, asm => { action(asm); return true; });

    #region AUD-014: Multi-level Randomized MBA (Int32, Int64, Mul)

    [Fact]
    public async Task Aud014_Mba_RewritesInt32Int64AndMulWithRandomizedMultiLevelIdentities_AndExecutesIdentically()
    {
        const string source = """
            public static class MbaWave3
            {
                public static int Add32(int a, int b) => unchecked(a + b);
                public static int Sub32(int a, int b) => unchecked(a - b);
                public static int Mul32(int a, int b) => unchecked(a * b);
                public static int Xor32(int a, int b) => a ^ b;
                public static int And32(int a, int b) => a & b;
                public static int Or32(int a, int b) => a | b;

                public static long Add64(long a, long b) => unchecked(a + b);
                public static long Sub64(long a, long b) => unchecked(a - b);
                public static long Mul64(long a, long b) => unchecked(a * b);
                public static long Xor64(long a, long b) => a ^ b;
                public static long And64(long a, long b) => a & b;
                public static long Or64(long a, long b) => a | b;

                public static int ConstMix32(int x) => unchecked((x ^ 0x517CC1B7) + 123456789);
                public static long ConstMix64(long x) => unchecked((x ^ 0x1122334455667788L) + 987654321012345L);
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "Aud014Mba", source);
        var out1 = Path.Combine(_dir, "Aud014Mba.run1.dll");
        var out2 = Path.Combine(_dir, "Aud014Mba.run2.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.EncryptIntegers = false;
        settings.ConstantEncryption.EncryptLongs = false;
        settings.ConstantEncryption.EncryptFloats = false;
        settings.ConstantEncryption.EncryptDoubles = false;
        settings.ConstantEncryption.EnableMbaExpressions = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var res1 = await service.ObfuscateAsync(inputPath, out1, settings);
        res1.Success.ShouldBeTrue(res1.ErrorMessage);
        var res2 = await service.ObfuscateAsync(inputPath, out2, settings);
        res2.Success.ShouldBeTrue(res2.ErrorMessage);

        var allMethods = new[]
        {
            "Add32", "Sub32", "Mul32", "Xor32", "And32", "Or32",
            "Add64", "Sub64", "Mul64", "Xor64", "And64", "Or64",
            "ConstMix32", "ConstMix64"
        };

        using (var m1 = ModuleDefMD.Load(await File.ReadAllBytesAsync(out1)))
        using (var m2 = ModuleDefMD.Load(await File.ReadAllBytesAsync(out2)))
        {
            var t1 = m1.Types.Single(t => t.Name == "MbaWave3");
            var t2 = m2.Types.Single(t => t.Name == "MbaWave3");

            var distinctShapes = 0;
            foreach (var name in allMethods)
            {
                var fn1 = t1.FindMethod(name)!;
                var fn2 = t2.FindMethod(name)!;

                fn1.Body.Variables.Count.ShouldBeGreaterThanOrEqualTo(1, $"{name} should allocate MBA locals");
                fn1.Body.Instructions.Count.ShouldBeGreaterThan(10, $"{name} should expand into multi-level MBA");

                var sig1 = string.Join(",", fn1.Body.Instructions.Select(i => i.OpCode.Code));
                var sig2 = string.Join(",", fn2.Body.Instructions.Select(i => i.OpCode.Code));
                if (!string.Equals(sig1, sig2, StringComparison.Ordinal))
                    distinctShapes++;
            }

            // Across 14 methods with randomized multi-level MBA, two builds must diversify shapes.
            distinctShapes.ShouldBeGreaterThanOrEqualTo(4);
        }

        var pairs32 = new (int A, int B)[]
        {
            (0, 0), (0, -1), (-1, -1), (1, 1),
            (int.MinValue, 0), (int.MinValue, -1), (int.MinValue, 1), (int.MinValue, int.MinValue),
            (int.MaxValue, 1), (int.MaxValue, -1), (int.MaxValue, int.MinValue), (int.MaxValue, int.MaxValue),
            (0x12345678, unchecked((int)0x9ABCDEF1)), (-987654321, 135792468)
        };

        var pairs64 = new (long A, long B)[]
        {
            (0L, 0L), (0L, -1L), (-1L, -1L), (1L, -1L),
            (long.MinValue, 0L), (long.MinValue, -1L), (long.MinValue, 1L), (long.MinValue, long.MinValue),
            (long.MaxValue, 1L), (long.MaxValue, -1L), (long.MaxValue, long.MinValue), (long.MaxValue, long.MaxValue),
            (0x123456789ABCDEF0L, unchecked((long)0xFEDCBA9876543211UL)), (-1234567890123456789L, 987654321098765432L)
        };

        foreach (var outPath in new[] { out1, out2 })
        {
            WithLoadedAssembly(outPath, asm =>
            {
                var t = asm.GetType("MbaWave3")!;
                foreach (var (a, b) in pairs32)
                {
                    ((int)t.GetMethod("Add32")!.Invoke(null, [a, b])!).ShouldBe(unchecked(a + b));
                    ((int)t.GetMethod("Sub32")!.Invoke(null, [a, b])!).ShouldBe(unchecked(a - b));
                    ((int)t.GetMethod("Mul32")!.Invoke(null, [a, b])!).ShouldBe(unchecked(a * b));
                    ((int)t.GetMethod("Xor32")!.Invoke(null, [a, b])!).ShouldBe(a ^ b);
                    ((int)t.GetMethod("And32")!.Invoke(null, [a, b])!).ShouldBe(a & b);
                    ((int)t.GetMethod("Or32")!.Invoke(null, [a, b])!).ShouldBe(a | b);
                    ((int)t.GetMethod("ConstMix32")!.Invoke(null, [a])!).ShouldBe(unchecked((a ^ 0x517CC1B7) + 123456789));
                }

                foreach (var (a, b) in pairs64)
                {
                    ((long)t.GetMethod("Add64")!.Invoke(null, [a, b])!).ShouldBe(unchecked(a + b));
                    ((long)t.GetMethod("Sub64")!.Invoke(null, [a, b])!).ShouldBe(unchecked(a - b));
                    ((long)t.GetMethod("Mul64")!.Invoke(null, [a, b])!).ShouldBe(unchecked(a * b));
                    ((long)t.GetMethod("Xor64")!.Invoke(null, [a, b])!).ShouldBe(a ^ b);
                    ((long)t.GetMethod("And64")!.Invoke(null, [a, b])!).ShouldBe(a & b);
                    ((long)t.GetMethod("Or64")!.Invoke(null, [a, b])!).ShouldBe(a | b);
                    ((long)t.GetMethod("ConstMix64")!.Invoke(null, [a])!).ShouldBe(unchecked((a ^ 0x1122334455667788L) + 987654321012345L));
                }
            });
        }
    }

    #endregion

    #region AUD-015: Diversified CFF State Encodings, Realistic Bogus Blocks & Data-Dependent Opaque Predicates

    [Fact]
    public async Task Aud015_ControlFlow_EmitsAllThreeStateEncodings_RealisticBogusBlocks_AndExecutesIdentically()
    {
        var methodDefs = new System.Text.StringBuilder();
        methodDefs.AppendLine("public static class CffWave3 {");
        for (var m = 0; m < 24; m++)
        {
            methodDefs.AppendLine($$"""
                public static int Compute{{m}}(int x, int y)
                {
                    int acc = {{m + 3}};
                    for (int i = 0; i < 6; i++)
                    {
                        if (((x + i) & 1) == 0)
                            acc = unchecked(acc * 3 + y - i);
                        else
                            acc = unchecked((acc ^ x) + (y << 1) + i);
                    }
                    return acc;
                }
            """);
        }
        methodDefs.AppendLine("}");

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "Aud015Cff", methodDefs.ToString());
        var outputPath = Path.Combine(_dir, "Aud015Cff.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Switch;
        settings.ControlFlow.Intensity = 100;

        using (var module = ModuleDefMD.Load(await File.ReadAllBytesAsync(inputPath)))
        {
            var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 4242);
            var res = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            res.Success.ShouldBeTrue(res.ErrorMessage);
            res.Statistics.MethodsControlFlowObfuscated.ShouldBe(24);

            var type = module.Types.Single(t => t.Name == "CffWave3");
            var sawXorOffset = false;
            var sawAffine = false;
            var sawFeistel = false;
            var sawLoopBackBogus = false;
            var trapExceptionTypes = new HashSet<string>(StringComparer.Ordinal);

            foreach (var method in type.Methods.Where(m => m.Name.String.StartsWith("Compute", StringComparison.Ordinal)))
            {
                var ins = method.Body.Instructions;
                var sw = ins.Single(i => i.OpCode == OpCodes.Switch);
                var swIdx = ins.IndexOf(sw);

                if (ins[swIdx - 1].OpCode == OpCodes.Mul)
                {
                    sawAffine = true;
                }
                else if (ins[swIdx - 1].OpCode == OpCodes.Sub &&
                         swIdx >= 10 &&
                         ins.Skip(Math.Max(0, swIdx - 25)).Take(25).Any(i => i.OpCode == OpCodes.Shr_Un))
                {
                    sawFeistel = true;
                }
                else if (ins[swIdx - 1].OpCode == OpCodes.Sub)
                {
                    sawXorOffset = true;
                }

                // Check realistic bogus blocks: both loopback bogus blocks (ldloc stateVar; ldc; xor; ldc; xor; stloc stateVar; br dispatcher)
                // and diversified exception traps.
                var targets = (IList<Instruction>)sw.Operand!;
                foreach (var tgt in targets)
                {
                    var tidx = ins.IndexOf(tgt);
                    if (tidx >= 0 && tidx + 6 < ins.Count &&
                        ins[tidx].IsLdloc() &&
                        ins[tidx + 2].OpCode == OpCodes.Xor &&
                        ins[tidx + 4].OpCode == OpCodes.Xor &&
                        ins[tidx + 5].IsStloc() &&
                        ins[tidx + 6].OpCode == OpCodes.Br)
                    {
                        sawLoopBackBogus = true;
                    }
                }

                for (var i = 1; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Throw && ins[i - 1].OpCode == OpCodes.Newobj && ins[i - 1].Operand is IMethod ctor)
                        trapExceptionTypes.Add(ctor.DeclaringType.FullName);
                }
            }

            sawXorOffset.ShouldBeTrue("expected XorOffset CFF state encoding");
            sawAffine.ShouldBeTrue("expected Affine CFF state encoding");
            sawFeistel.ShouldBeTrue("expected Feistel2 CFF state encoding");
            sawLoopBackBogus.ShouldBeTrue("expected realistic loopback bogus blocks");
            trapExceptionTypes.Count.ShouldBeGreaterThanOrEqualTo(2, "expected diversified trap exception types");

            module.Write(outputPath);
        }

        // Verify runtime equivalence against un-obfuscated baseline.
        int Expected(int m, int x, int y)
        {
            var acc = m + 3;
            for (var i = 0; i < 6; i++)
            {
                if (((x + i) & 1) == 0)
                    acc = unchecked(acc * 3 + y - i);
                else
                    acc = unchecked((acc ^ x) + (y << 1) + i);
            }
            return acc;
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("CffWave3")!;
            for (var m = 0; m < 24; m++)
            {
                var fn = t.GetMethod($"Compute{m}")!;
                foreach (var (x, y) in new[] { (0, 0), (-7, 13), (int.MaxValue, int.MinValue), (42, -99) })
                    ((int)fn.Invoke(null, [x, y])!).ShouldBe(Expected(m, x, y));
            }
        });
    }

    [Fact]
    public async Task Aud015_OpaquePredicates_UseDataDependentPredicatesAndDiversifiedTraps_AndExecuteIdentically()
    {
        const string source = """
            public static class OpaqueWave3
            {
                public static long Mix(int a, int b, long c)
                {
                    long acc = c;
                    for (int i = 0; i < 20; i++)
                    {
                        acc = unchecked(acc + a * (i + 1) - (b ^ i));
                        a = unchecked(a + 7);
                        b = unchecked(b ^ (a + i));
                    }
                    return acc;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "Aud015Opaque", source);
        var outputPath = Path.Combine(_dir, "Aud015Opaque.obf.dll");

        using (var module = ModuleDefMD.Load(await File.ReadAllBytesAsync(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.ControlFlow.Enabled = true;
            settings.ControlFlow.Mode = ControlFlowMode.OpaquePredicate;
            settings.ControlFlow.Intensity = 100;

            var cf = new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance, seed: 9001);
            var res = await cf.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            res.Success.ShouldBeTrue(res.ErrorMessage);

            var method = module.Types.Single(t => t.Name == "OpaqueWave3").FindMethod("Mix")!;
            var ins = method.Body.Instructions;

            var trapTypes = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 1; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Throw && ins[i - 1].OpCode == OpCodes.Newobj && ins[i - 1].Operand is IMethod ctor)
                    trapTypes.Add(ctor.DeclaringType.FullName);
            }

            trapTypes.Count.ShouldBeGreaterThanOrEqualTo(2, "opaque predicate traps should not uniformly throw InvalidOperationException");

            // Trivial BCL tautology (x ^ x == 0 via TickCount) should be gone.
            var hasTrivialTickXor = false;
            for (var i = 0; i < ins.Count - 2; i++)
            {
                if (ins[i].OpCode == OpCodes.Call &&
                    ins[i].Operand is IMethod m && m.Name == "get_TickCount" &&
                    ins[i + 1].OpCode == OpCodes.Dup &&
                    ins[i + 2].OpCode == OpCodes.Xor)
                {
                    hasTrivialTickXor = true;
                }
            }
            hasTrivialTickXor.ShouldBeFalse();

            module.Write(outputPath);
        }

        static long Expected(int a, int b, long c)
        {
            var acc = c;
            for (var i = 0; i < 20; i++)
            {
                acc = unchecked(acc + a * (i + 1) - (b ^ i));
                a = unchecked(a + 7);
                b = unchecked(b ^ (a + i));
            }
            return acc;
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var fn = asm.GetType("OpaqueWave3")!.GetMethod("Mix")!;
            foreach (var (a, b, c) in new[] { (0, 0, 0L), (17, -42, 1234567890123L), (int.MinValue, int.MaxValue, long.MinValue) })
                ((long)fn.Invoke(null, [a, b, c])!).ShouldBe(Expected(a, b, c));
        });
    }

    #endregion

    #region AUD-016: VM Tier-3+ (Handler Cloning, Live-State Decoys, Scrambled Static Switches, Encrypted InitStatic)

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task Aud016_VmTier3Plus_ClonesHandlers_IntegratesLiveDecoys_ScramblesStaticSwitches_AndEncryptsInitStatic(
        RuntimeProfile profile)
    {
        const string source = """
            using System;
            namespace VmWave3
            {
                public sealed class BoxedItem
                {
                    public int Value;
                    public BoxedItem(int v) => Value = v;
                    public int Scale(int k) => Value * k;
                }

                public static class Runner
                {
                    public static int Compute(int a, int b)
                    {
                        var item = new BoxedItem(a + b);
                        int sum = 0;
                        for (int i = 0; i < 10; i++)
                        {
                            sum = unchecked(sum + (item.Scale(i + 1) ^ (a - b)));
                            item.Value = unchecked(item.Value + 1);
                        }
                        return sum;
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"Aud016Vm_{profile}", source);
        var outputPath = Path.Combine(_dir, $"Aud016Vm_{profile}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.Virtualization.Enabled = true;
        settings.Virtualization.MaxMethods = 16;

        using var container = CoreServicesTestSupport.BuildContainer();
        var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        using (var obf = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            var vmType = obf.Types.Single(t => t.Name == "Vm");
            var runMethod = vmType.FindMethod("Run")!;
            var mainSwitch = runMethod.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Switch && i.Operand is Instruction[])
                .Select(i => (Instruction[])i.Operand!)
                .OrderByDescending(t => t.Length)
                .First();

            // 1) Handler cloning: total switch slots include OpCount + BogusSwitchSlotCount + CloneSlotCount.
            mainSwitch.Length.ShouldBe(VmSeed.TotalSwitchSlotCount);

            var cctor = vmType.FindStaticConstructor()!;
            var callInitIdx = cctor.Body.Instructions
                .Select((instr, idx) => (instr, idx))
                .Single(x => x.instr.OpCode == OpCodes.Call && x.instr.Operand is IMethod m && m.Name == "Init")
                .idx;
            var opMapMask = (byte)cctor.Body.Instructions[callInitIdx - 3].GetLdcI4Value();
            var opMapRaw = vmType.FindField("rva_opMap")!.InitialValue!;
            var unmaskedSlots = new HashSet<int>();
            for (var i = 0; i < 256; i++)
            {
                var v = (byte)(opMapRaw[i] ^ (byte)(opMapMask ^ (i * 31)));
                if (v != 0xFF)
                    unmaskedSlots.Add(v - 1);
            }
            unmaskedSlots.Count.ShouldBe(VmSeed.OpCount + VmSeed.CloneSlotCount);

            // 2) Live-state decoy integration: every decoy slot begins by reading live state (ldloc or ldarg.0), not bare ldc.i4.
            var decoySlots = Enumerable.Range(0, mainSwitch.Length).Where(s => !unmaskedSlots.Contains(s)).ToArray();
            decoySlots.Length.ShouldBe(VmSeed.BogusSwitchSlotCount);
            foreach (var d in decoySlots)
            {
                var head = mainSwitch[d];
                (head.IsLdloc() || head.OpCode == OpCodes.Ldarg_0).ShouldBeTrue(
                    $"decoy slot {d} should integrate live VM state at entry (got {head.OpCode})");
            }

            // 3) Scrambled static dispatch tables: TryInvokeDirect uses bounds check + xor/mul/add/and before switch.
            var invokeDirect = vmType.FindMethod("TryInvokeDirect")!;
            var invIns = invokeDirect.Body.Instructions;
            invIns.ShouldContain(i => i.OpCode == OpCodes.Switch);
            invIns.ShouldContain(i => i.OpCode == OpCodes.Bge_Un || i.OpCode == OpCodes.Bge_Un_S);
            invIns.ShouldContain(i => i.OpCode == OpCodes.Xor);
            invIns.ShouldContain(i => i.OpCode == OpCodes.Mul);
            invIns.ShouldContain(i => i.OpCode == OpCodes.And);

            // 4) Encrypted InitStatic metadata arrays: masks passed to InitStatic are non-zero and raw bytes differ from unmasked.
            var callInitStaticIdx = cctor.Body.Instructions
                .Select((instr, idx) => (instr, idx))
                .Single(x => x.instr.OpCode == OpCodes.Call && x.instr.Operand is IMethod m && m.Name == "InitStatic")
                .idx;
            var metaByteMask = (byte)cctor.Body.Instructions[callInitStaticIdx - 2].GetLdcI4Value();
            var metaIntMask = cctor.Body.Instructions[callInitStaticIdx - 1].GetLdcI4Value();
            metaByteMask.ShouldNotBe((byte)0);
            metaIntMask.ShouldNotBe(0);

            var rawRetKinds = vmType.FindField("rva_retKinds")!.InitialValue!;
            var unmaskedRetKinds = VmSeed.MaskStaticMetaBytes(rawRetKinds, metaByteMask, 0);
            rawRetKinds.ShouldNotBe(unmaskedRetKinds);
        }

        // Runtime execution check.
        static int Expected(int a, int b)
        {
            var val = a + b;
            var sum = 0;
            for (var i = 0; i < 10; i++)
            {
                sum = unchecked(sum + ((val * (i + 1)) ^ (a - b)));
                val = unchecked(val + 1);
            }
            return sum;
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var fn = asm.GetType("VmWave3.Runner")!.GetMethod("Compute")!;
            foreach (var (a, b) in new[] { (3, 7), (-11, 25), (100, -40), (0, 0) })
                ((int)fn.Invoke(null, [a, b])!).ShouldBe(Expected(a, b));
        });
    }

    #endregion

    #region AUD-017: ReferenceProxy CSPRNG Seeding, Dummy-Argument Index Folding & Flattened .cctor

    [Fact]
    public async Task Aud017_ReferenceProxy_UsesCsprngLayouts_FoldsDummyArgsIntoFtnIndex_AndFlattensCctor()
    {
        const string source = """
            public static class RefProxyWave3
            {
                public static int TargetA(int x, int y) => unchecked((x * 3) + y);
                public static int TargetB(int x, int y, int z) => unchecked((x ^ y) - z);
                public static int TargetC(int x) => unchecked(x * 7 + 1);
                public static int TargetD(int a, int b, int c, int d) => unchecked(a + b * 2 + c * 3 + d * 4);

                public static int CallAll(int v)
                {
                    int r1 = TargetA(v, v + 1);
                    int r2 = TargetA(v + 2, v + 3); // second call site to same proxy
                    int r3 = TargetB(v, r1, r2);
                    int r4 = TargetC(r3);
                    int r5 = TargetD(v, r1, r2, r4);
                    return unchecked(r1 + r2 + r3 + r4 + r5);
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "Aud017RefProxy", source);
        var out1 = Path.Combine(_dir, "Aud017RefProxy.run1.dll");
        var out2 = Path.Combine(_dir, "Aud017RefProxy.run2.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.ReferenceProxy = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        (await service.ObfuscateAsync(inputPath, out1, settings)).Success.ShouldBeTrue();
        (await service.ObfuscateAsync(inputPath, out2, settings)).Success.ShouldBeTrue();

        using (var m1 = ModuleDefMD.Load(await File.ReadAllBytesAsync(out1)))
        using (var m2 = ModuleDefMD.Load(await File.ReadAllBytesAsync(out2)))
        {
            var buckets1 = m1.Types.Where(t => t.Namespace == "Obfy.Runtime" && t.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal)).ToList();
            buckets1.ShouldNotBeEmpty();

            // 1) Pointer-table .cctor must be CFF-flattened with OpCodes.Switch.
            var flattenedCctorCount = 0;
            var foldedProxyCount = 0;
            foreach (var bucket in buckets1)
            {
                var cctor = bucket.FindStaticConstructor();
                if (cctor is not null && cctor.HasBody)
                {
                    cctor.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Switch,
                        $"{bucket.Name}..cctor should be flattened into a CFF switch state machine");
                    flattenedCctorCount++;
                }

                // 2) Pointer-table proxies with dummy arguments must XOR-fold dummy ldargs before ldsfld _fm.
                foreach (var proxy in bucket.Methods.Where(m => !m.IsStaticConstructor && m.HasBody))
                {
                    var ins = proxy.Body.Instructions;
                    var ftnIdx = ins.ToList().FindIndex(i => i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_ftn");
                    var fmIdx = ins.ToList().FindIndex(i => i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.Name == "_fm");
                    if (ftnIdx >= 0 && fmIdx > ftnIdx)
                    {
                        var between = ins.Skip(ftnIdx + 1).Take(fmIdx - ftnIdx - 1).ToList();
                        between.Any(i => i.IsLdarg()).ShouldBeTrue("dummy argument must be folded into _ftn index");
                        between.Any(i => i.OpCode == OpCodes.Xor).ShouldBeTrue("dummy argument must be XOR-folded");
                        foldedProxyCount++;
                    }
                }
            }

            flattenedCctorCount.ShouldBeGreaterThan(0);
            foldedProxyCount.ShouldBeGreaterThan(0);

            // 3) Per-build CSPRNG layout seeding: proxy parameter signatures/masks differ across two builds.
            string Snapshot(ModuleDef mod)
            {
                var b = mod.Types
                    .Where(t => t.Namespace == "Obfy.Runtime" && t.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal))
                    .OrderBy(t => t.Name.String, StringComparer.Ordinal)
                    .SelectMany(t => t.Methods.Where(m => !m.IsStaticConstructor).OrderBy(m => m.Name.String, StringComparer.Ordinal))
                    .Select(m => $"{m.Parameters.Count}:{string.Join(",", m.Body.Instructions.Where(i => i.IsLdcI4()).Select(i => i.GetLdcI4Value()))}");
                return string.Join("|", b);
            }

            Snapshot(m1).ShouldNotBe(Snapshot(m2));
        }

        static int Expected(int v)
        {
            var r1 = unchecked((v * 3) + (v + 1));
            var r2 = unchecked(((v + 2) * 3) + (v + 3));
            var r3 = unchecked((v ^ r1) - r2);
            var r4 = unchecked(r3 * 7 + 1);
            var r5 = unchecked(v + r1 * 2 + r2 * 3 + r4 * 4);
            return unchecked(r1 + r2 + r3 + r4 + r5);
        }

        foreach (var path in new[] { out1, out2 })
        {
            WithLoadedAssembly(path, asm =>
            {
                var fn = asm.GetType("RefProxyWave3")!.GetMethod("CallAll")!;
                foreach (var v in new[] { 0, 1, -13, 42, 12345 })
                    ((int)fn.Invoke(null, [v])!).ShouldBe(Expected(v));
            });
        }
    }

    #endregion

    #region AUD-018: Native x64 Compiler Diversification & Single-ABI Targeting Option

    [Fact]
    public void Aud018_IlToX64Compiler_DiversifiesMachineCode_SplitsConstants_AndScramblesSwitchTables()
    {
        const string source = """
            public static class NativeLeafWave3
            {
                public static int DispatchAndMix(int sel, int x, int y)
                {
                    int acc = unchecked((x + y) ^ 0x517CC1B7);
                    switch (sel)
                    {
                        case 0: return unchecked(acc + (x & y));
                        case 1: return unchecked(acc - (x | y));
                        case 2: return unchecked((acc ^ x) * 13);
                        case 3: return unchecked(acc + 0x13572468);
                        default: return unchecked(acc - 0x24681357);
                    }
                }

                public static long Mix64(long a, long b) =>
                    unchecked(((a + b) ^ 0x1122334455667788L) - (a & b));
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "Aud018X64", source);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath));
        var type = module.Types.Single(t => t.Name == "NativeLeafWave3");
        var dispatch = type.FindMethod("DispatchAndMix")!;
        var mix64 = type.FindMethod("Mix64")!;

        IlToX64Compiler.TryCompile(dispatch, module, NativeAbi.Win64, out var winA, out _).ShouldBeTrue();
        IlToX64Compiler.TryCompile(dispatch, module, NativeAbi.Win64, out var winB, out _).ShouldBeTrue();
        IlToX64Compiler.TryCompile(dispatch, module, NativeAbi.SysVAmd64, out var sysvA, out _).ShouldBeTrue();
        IlToX64Compiler.TryCompile(mix64, module, NativeAbi.Win64, out var mix64Bytes, out _).ShouldBeTrue();

        // Randomized register/frame layout, constant splitting, x64 MBA, and scrambled jump tables make every compile distinct.
        winA.ShouldNotBe(winB);
        sysvA.Length.ShouldBeGreaterThan(0);

        // Plaintext 32-bit and 64-bit magic constants must NOT appear verbatim in emitted x64 code.
        var magic32 = BitConverter.GetBytes(0x517CC1B7);
        var magic64 = BitConverter.GetBytes(0x1122334455667788L);
        ContainsSubsequence(winA, magic32).ShouldBeFalse("32-bit constant should be split at x64 level");
        ContainsSubsequence(mix64Bytes, magic64).ShouldBeFalse("64-bit constant should be split at x64 level");
    }

    [Fact]
    public void Aud018_Settings_NativeOffloadAbi_DefaultsClonePresetConfigLoaderAndSchema()
    {
        var defaults = new ObfySettings();
        defaults.Protection.NativeOffloadAbi.ShouldBe(NativeOffloadAbi.All);

        foreach (var preset in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var s = ObfySettings.ForLevel(preset);
            s.Protection.NativeOffloadAbi.ShouldBe(NativeOffloadAbi.All);
            s.Protection.NativeOffloadAbi = NativeOffloadAbi.Win64;
            ObfyConfigLoader.DiffersFromPreset(s).ShouldBeTrue();
            s.ApplyLevel();
            s.Protection.NativeOffloadAbi.ShouldBe(NativeOffloadAbi.All);
        }

        var custom = ObfySettings.ForLevel(ObfuscationLevel.Custom);
        custom.Protection.NativeOffloadAbi = NativeOffloadAbi.SysVAmd64;
        var cloned = custom.Clone();
        cloned.Protection.NativeOffloadAbi.ShouldBe(NativeOffloadAbi.SysVAmd64);
        cloned.Protection.NativeOffloadAbi = NativeOffloadAbi.Win64;
        custom.Protection.NativeOffloadAbi.ShouldBe(NativeOffloadAbi.SysVAmd64);

        var loaded = ObfyConfigLoader.LoadFromJson("""
            {
              "level": "Custom",
              "protection": {
                "nativeOffload": true,
                "nativeOffloadAbi": "Win64"
              }
            }
            """);
        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.Protection.NativeOffloadAbi.ShouldBe(NativeOffloadAbi.Win64);

        var schemaPath = Path.Combine(RepoRoot(), "schemas", "obfy.schema.json");
        using var schemaDoc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var prop = schemaDoc.RootElement
            .GetProperty("properties")
            .GetProperty("protection")
            .GetProperty("properties")
            .GetProperty("nativeOffloadAbi");
        prop.GetProperty("default").GetString().ShouldBe("All");
    }

    [Fact]
    public async Task Aud018_NativeOffload_SingleAbiTargeting_EmitsOnlySelectedAbiAndExecutesCorrectly()
    {
        const string source = """
            public static class SingleAbiLeaf
            {
                public static int SwitchCompute(int mode, int x, int y)
                {
                    int z = unchecked((x + y) ^ 0x517CC1B7);
                    switch (mode)
                    {
                        case 0: return unchecked(z + (x & y));
                        case 1: return unchecked(z - (x | y));
                        case 2: return unchecked(z ^ (x - y));
                        case 3: return unchecked(z * 3 + x);
                        default: return unchecked(z - y);
                    }
                }

                public static long Arithmetic64(long a, long b) =>
                    unchecked(((a + b) - (a & b)) ^ ((a | b) + 0x1122334455667788L));

                public static int SafeDiv(int a, int b) => a / b;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "Aud018SingleAbi", source);
        var outAll = Path.Combine(_dir, "Aud018SingleAbi.all.dll");
        var outWin = Path.Combine(_dir, "Aud018SingleAbi.win64.dll");
        var outSysV = Path.Combine(_dir, "Aud018SingleAbi.sysv.dll");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var settingsAll = CoreServicesTestSupport.AllOff();
        settingsAll.Protection.NativeOffload = true;
        settingsAll.Protection.NativeOffloadAbi = NativeOffloadAbi.All;
        (await service.ObfuscateAsync(inputPath, outAll, settingsAll)).Success.ShouldBeTrue();

        var settingsWin = CoreServicesTestSupport.AllOff();
        settingsWin.Protection.NativeOffload = true;
        settingsWin.Protection.NativeOffloadAbi = NativeOffloadAbi.Win64;
        (await service.ObfuscateAsync(inputPath, outWin, settingsWin)).Success.ShouldBeTrue();

        var settingsSysV = CoreServicesTestSupport.AllOff();
        settingsSysV.Protection.NativeOffload = true;
        settingsSysV.Protection.NativeOffloadAbi = NativeOffloadAbi.SysVAmd64;
        (await service.ObfuscateAsync(inputPath, outSysV, settingsSysV)).Success.ShouldBeTrue();

        int allBlobLen;
        using (var modAll = ModuleDefMD.Load(await File.ReadAllBytesAsync(outAll)))
        {
            var helper = modAll.Types.Single(t => t.Name == "<NativeOffload>");
            allBlobLen = helper.FindField("_blob")!.InitialValue!.Length;
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(96);
        }

        using (var modWin = ModuleDefMD.Load(await File.ReadAllBytesAsync(outWin)))
        {
            var helper = modWin.Types.Single(t => t.Name == "<NativeOffload>");
            var winBlobLen = helper.FindField("_blob")!.InitialValue!.Length;
            winBlobLen.ShouldBeLessThan(allBlobLen);
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(32);
            helper.Methods.Any(m => m.Name == "VirtualAlloc").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "mmap").ShouldBeFalse("Win64-only build must omit libc P/Invokes");
        }

        using (var modSysV = ModuleDefMD.Load(await File.ReadAllBytesAsync(outSysV)))
        {
            var helper = modSysV.Types.Single(t => t.Name == "<NativeOffload>");
            var sysvBlobLen = helper.FindField("_blob")!.InitialValue!.Length;
            sysvBlobLen.ShouldBeLessThan(allBlobLen);
            helper.FindField("_h")!.InitialValue!.Length.ShouldBe(32);
            helper.Methods.Any(m => m.Name == "mmap").ShouldBeTrue();
            helper.Methods.Any(m => m.Name == "VirtualAlloc").ShouldBeFalse("SysVAmd64-only build must omit kernel32 P/Invokes");
        }

        // Execute the matching host ABI output on x64 and verify mismatch throws PlatformNotSupportedException.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            var matchingPath = OperatingSystem.IsWindows() ? outWin : outSysV;
            var mismatchedPath = OperatingSystem.IsWindows() ? outSysV : outWin;

            static int ExpectedSwitch(int mode, int x, int y)
            {
                var z = unchecked((x + y) ^ 0x517CC1B7);
                return mode switch
                {
                    0 => unchecked(z + (x & y)),
                    1 => unchecked(z - (x | y)),
                    2 => unchecked(z ^ (x - y)),
                    3 => unchecked(z * 3 + x),
                    _ => unchecked(z - y)
                };
            }

            static long Expected64(long a, long b) =>
                unchecked(((a + b) - (a & b)) ^ ((a | b) + 0x1122334455667788L));

            WithLoadedAssembly(matchingPath, asm =>
            {
                var t = asm.GetType("SingleAbiLeaf")!;
                var swFn = t.GetMethod("SwitchCompute")!;
                foreach (var mode in new[] { -1, 0, 1, 2, 3, 4, 99 })
                {
                    ((int)swFn.Invoke(null, [mode, 12345, -6789])!).ShouldBe(ExpectedSwitch(mode, 12345, -6789));
                }

                var a64 = t.GetMethod("Arithmetic64")!;
                ((long)a64.Invoke(null, [0x0123456789ABCDEFL, -0x76543210FEDCBA9L])!)
                    .ShouldBe(Expected64(0x0123456789ABCDEFL, -0x76543210FEDCBA9L));

                var divFn = t.GetMethod("SafeDiv")!;
                ((int)divFn.Invoke(null, [42, 6])!).ShouldBe(7);
                var divZero = Should.Throw<TargetInvocationException>(() => divFn.Invoke(null, [42, 0]));
                divZero.InnerException.ShouldBeOfType<DivideByZeroException>();
                var ovf = Should.Throw<TargetInvocationException>(() => divFn.Invoke(null, [int.MinValue, -1]));
                ovf.InnerException.ShouldBeOfType<OverflowException>();
            });

            WithLoadedAssembly(mismatchedPath, asm =>
            {
                var fn = asm.GetType("SingleAbiLeaf")!.GetMethod("SwitchCompute")!;
                var ex = Should.Throw<TargetInvocationException>(() => fn.Invoke(null, [0, 1, 2]));
                var ti = ex.InnerException.ShouldBeOfType<TypeInitializationException>();
                ti.InnerException.ShouldBeOfType<PlatformNotSupportedException>();
            });
        }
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

    #endregion
}
