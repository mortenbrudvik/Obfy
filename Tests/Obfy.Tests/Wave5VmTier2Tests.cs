using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Virtualization;
using Obfy.Tests.CoreServices;
using Obfy.Tests.Virtualization;
using Shouldly;
using CilMethodAttributes = dnlib.DotNet.MethodAttributes;
using CilMethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using CilTypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public class Wave5VmTier2Tests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-w5-vm-tier2");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    // -------------------------------------------------------------------------
    // 1. Encrypted VM String & Constant Pools (OBF-028 / OBF-038)
    // -------------------------------------------------------------------------

    [Fact]
    public void VmSeed_PoolKeysAndBlobs_SeparateFromXorKeyAndHaveNoPlaintext()
    {
        var seed = Enumerable.Range(1, 32).Select(i => (byte)(i * 7 + 3)).ToArray();
        var xorKey = VmSeed.CreateXorKey(seed);
        var poolKey = VmSeed.CreatePoolKey(seed);
        var poolMask = VmSeed.CreatePoolKeyMask(seed);

        poolKey.Length.ShouldBe(32);
        poolKey.Take(8).SequenceEqual(xorKey).ShouldBeFalse();
        poolMask.ShouldNotBe((byte)0);

        byte[][] strings =
        [
            Encoding.UTF8.GetBytes("TOP_SECRET_ALPHA"),
            Encoding.UTF8.GetBytes("ANOTHER_PRIVATE_TOKEN_\U0001F600")
        ];
        var strBlob = VmSeed.EncryptStringPool(strings, poolKey);
        strBlob.Length.ShouldBeGreaterThan(0);
        ContainsBytes(strBlob, strings[0]).ShouldBeFalse();
        ContainsBytes(strBlob, strings[1]).ShouldBeFalse();

        long[] constants =
        [
            0x13572468,
            0x1122334455667788L,
            BitConverter.SingleToInt32Bits(12.345f),
            BitConverter.DoubleToInt64Bits(9876.54321d)
        ];
        var constBlob = VmSeed.EncryptConstantPool(constants, poolKey);
        constBlob.Length.ShouldBe(constants.Length * 8);
        foreach (var value in constants)
        {
            var raw = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(raw, value);
            ContainsBytes(constBlob, raw).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task VmPools_DefaultAndNativeAot_EncryptsAndDeduplicatesPools_AndExecutesIdentically(RuntimeProfile profile)
    {
        const string source = """
            using System;
            using System.Globalization;

            namespace VmPoolFixture
            {
                public static class PoolProbe
                {
                    public static string RepeatStrings(int count)
                    {
                        string acc = "";
                        for (int i = 0; i < count; i++)
                        {
                            acc += ((i & 1) == 0) ? "TOP_SECRET_ALPHA" : "TOP_SECRET_BETA";
                            acc += "|";
                        }
                        return acc;
                    }

                    public static string AlsoUsesAlpha() => "TOP_SECRET_ALPHA";

                    public static string AlsoUsesBeta() => "TOP_SECRET_BETA";

                    public static int ComputeI4(int x) => (x ^ 0x13572468) + 0x02461357;

                    public static int ComputeI4Again(int x) => x + 0x13572468;

                    public static long ComputeI8(long x) => x ^ 0x1122334455667788L;

                    public static double ComputeFloats(int factor)
                    {
                        float f = 12.345f * factor;
                        double d = 9876.54321d + f;
                        return Math.Round(d, 1);
                    }

                    public static int TrivialBoundaries(int n)
                    {
                        int sum = 0;
                        for (int i = -1; i <= 1; i++)
                            sum += i + n;
                        return sum;
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"VmPools_{profile}", source);
        var outputPath = Path.Combine(_dir, $"VmPools_{profile}.obf.dll");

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

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var run = vmType.FindMethod("Run").ShouldNotBeNull();
            var initPools = vmType.FindMethod("InitPools").ShouldNotBeNull();

            var cctor = vmType.FindStaticConstructor().ShouldNotBeNull();
            cctor.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == initPools).ShouldBeTrue();

            var codeBlob = vmType.Fields.Single(f => f.Name == "rva_code").InitialValue!;
            var strPoolBlob = vmType.Fields.Single(f => f.Name == "rva_strPool").InitialValue!;
            var constPoolBlob = vmType.Fields.Single(f => f.Name == "rva_constPool").InitialValue!;
            var xorKeyBlob = vmType.Fields.Single(f => f.Name == "rva_xorKey").InitialValue!;
            var poolKeyBlob = vmType.Fields.Single(f => f.Name == "rva_poolKey").InitialValue!;

            xorKeyBlob.Length.ShouldBe(8);
            poolKeyBlob.Length.ShouldBe(32);
            poolKeyBlob.Take(8).SequenceEqual(xorKeyBlob).ShouldBeFalse();

            var alphaBytes = Encoding.UTF8.GetBytes("TOP_SECRET_ALPHA");
            var betaBytes = Encoding.UTF8.GetBytes("TOP_SECRET_BETA");
            ContainsBytes(codeBlob, alphaBytes).ShouldBeFalse();
            ContainsBytes(codeBlob, betaBytes).ShouldBeFalse();
            ContainsBytes(strPoolBlob, alphaBytes).ShouldBeFalse();
            ContainsBytes(strPoolBlob, betaBytes).ShouldBeFalse();

            var i4Bytes = BitConverter.GetBytes(0x13572468);
            var i8Bytes = BitConverter.GetBytes(0x1122334455667788L);
            var r4Bytes = BitConverter.GetBytes(12.345f);
            var r8Bytes = BitConverter.GetBytes(9876.54321d);
            ContainsBytes(codeBlob, i4Bytes).ShouldBeFalse();
            ContainsBytes(codeBlob, i8Bytes).ShouldBeFalse();
            ContainsBytes(codeBlob, r4Bytes).ShouldBeFalse();
            ContainsBytes(codeBlob, r8Bytes).ShouldBeFalse();
            ContainsBytes(constPoolBlob, i4Bytes).ShouldBeFalse();
            ContainsBytes(constPoolBlob, i8Bytes).ShouldBeFalse();
            ContainsBytes(constPoolBlob, r4Bytes).ShouldBeFalse();
            ContainsBytes(constPoolBlob, r8Bytes).ShouldBeFalse();

            // Deduplication: 5 literal sites ("TOP_SECRET_ALPHA" x2, "TOP_SECRET_BETA" x2, "|") -> 3 unique pool entries.
            var poolCount = BinaryPrimitives.ReadInt32LittleEndian(strPoolBlob.AsSpan(0, 4));
            poolCount.ShouldBe(3);

            // Deduplication: 0x13572468 appears twice across ComputeI4/ComputeI4Again; 5 distinct non-trivial numerics total (2x i4 + i8 + r4 + r8).
            constPoolBlob.Length.ShouldBe(5 * 8);

            var probe = module.Types.Single(t => t.FullName == "VmPoolFixture.PoolProbe");
            foreach (var name in new[] { "RepeatStrings", "AlsoUsesAlpha", "AlsoUsesBeta", "ComputeI4", "ComputeI4Again", "ComputeI8", "ComputeFloats", "TrivialBoundaries" })
            {
                probe.FindMethod(name)!.Body.Instructions
                    .Any(i => i.OpCode == OpCodes.Call && i.Operand == run)
                    .ShouldBeTrue($"{name} must be virtualized");
            }

            if (profile == RuntimeProfile.NativeAot)
                AssertVmTypeHasNoDynamicReflectionCalls(vmType);
        }

        for (var iteration = 0; iteration < 3; iteration++)
        {
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "RepeatStrings", 4)
                .ShouldBe("TOP_SECRET_ALPHA|TOP_SECRET_BETA|TOP_SECRET_ALPHA|TOP_SECRET_BETA|");
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "AlsoUsesAlpha").ShouldBe("TOP_SECRET_ALPHA");
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "AlsoUsesBeta").ShouldBe("TOP_SECRET_BETA");
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "ComputeI4", 0x10203040)
                .ShouldBe((0x10203040 ^ 0x13572468) + 0x02461357);
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "ComputeI4Again", 100)
                .ShouldBe(100 + 0x13572468);
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "ComputeI8", 0x0102030405060708L)
                .ShouldBe(0x0102030405060708L ^ 0x1122334455667788L);
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "ComputeFloats", 2)
                .ShouldBe(Math.Round(9876.54321d + (12.345f * 2), 1));
            LoadAndInvoke(outputPath, "VmPoolFixture.PoolProbe", "TrivialBoundaries", 5)
                .ShouldBe(15);
        }
    }

    [Fact]
    public async Task VmPools_AntiTamperVerifyPatchedToRet_FailsPoolDecryption()
    {
        const string source = """
            namespace TamperPoolFixture
            {
                public static class PoolVault
                {
                    public static string SecretBanner() => "VAULT_SIGIL_99";
                    public static int SecretNumber(int salt) => salt ^ 0x2468ACE0;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "TamperPoolLib", source);
        var outputPath = Path.Combine(_dir, "TamperPoolLib.obf.dll");
        var patchedPath = Path.Combine(_dir, "TamperPoolLib.patched.dll");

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
            var unmask = antiTamper.FindMethod("UnmaskKey").ShouldNotBeNull();
            var verify = antiTamper.FindMethod("Verify").ShouldNotBeNull();
            var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var cctor = vmType.FindStaticConstructor().ShouldNotBeNull();

            // Both _xorKey and _poolKey must be unmasked through <AntiTamper>.UnmaskKey.
            cctor.Body.Instructions.Count(i => i.OpCode == OpCodes.Call && i.Operand == unmask).ShouldBe(2);
            verifyIlStartOffset = GetMethodIlStartFileOffset(module, obfBytes, verify);
        }

        LoadAndInvoke(outputPath, "TamperPoolFixture.PoolVault", "SecretBanner").ShouldBe("VAULT_SIGIL_99");
        LoadAndInvoke(outputPath, "TamperPoolFixture.PoolVault", "SecretNumber", 17).ShouldBe(17 ^ 0x2468ACE0);

        var patchedBytes = (byte[])obfBytes.Clone();
        patchedBytes[verifyIlStartOffset] = 0x2A; // ret
        File.WriteAllBytes(patchedPath, patchedBytes);

        var tie = Should.Throw<TargetInvocationException>(() =>
            LoadAndInvoke(patchedPath, "TamperPoolFixture.PoolVault", "SecretBanner"));
        tie.InnerException.ShouldNotBeNull();

        var numTie = Should.Throw<TargetInvocationException>(() =>
            LoadAndInvoke(patchedPath, "TamperPoolFixture.PoolVault", "SecretNumber", 17));
        numTie.InnerException.ShouldNotBeNull();
    }

    [Fact]
    public void VmPools_WrongPoolKey_FailsClosedOnDecryption()
    {
        var module = CreateModule("WrongPoolKey");
        var lib = CreateStaticType(module, "Vault");
        var method = new MethodDefUser(
            "Secret",
            MethodSig.CreateStatic(module.CorLibTypes.String),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "POOL_BOUND_SECRET"));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        lib.Methods.Add(method);

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, new Dictionary<MethodDef, int>(), tables, out var code, out var reason)
            .ShouldBeTrue(reason);

        var goodPoolKey = Enumerable.Repeat((byte)0x5A, 32).ToArray();
        var wrongPoolKey = Enumerable.Repeat((byte)0xA5, 32).ToArray();
        var strPoolBlob = VmSeed.EncryptStringPool(tables.StringPool, goodPoolKey);
        var identity = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var xorKey = new byte[8];
        VmSeed.Apply(code, identity, xorKey);

        var context = PipelineContext.ForAssembly(module, new ObfySettings());
        var vmType = VmImporter.Import(
            context, code, [0], identity, xorKey,
            tables.Methods, tables.Fields, tables.Types,
            [module.CorLibTypes.String.ToTypeDefOrRef()],
            strPoolBlob: strPoolBlob,
            constPoolBlob: Array.Empty<byte>(),
            poolKey: wrongPoolKey);
        VmImporter.WriteStub(method, vmType.FindMethod("Run")!, 0);

        var ex = Should.Throw<InvalidOperationException>(() =>
            VmExecuteHarness.Invoke(module, "Vault", "Secret"));
        ex.Message.ShouldNotContain("string pool", Case.Insensitive);
        ex.Message.ShouldNotContain("Obfy", Case.Insensitive);
    }

    // -------------------------------------------------------------------------
    // 2. Managed Exception Handling in VM (try/catch/finally/fault/using/rethrow)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task VmEh_DefaultAndNativeAot_CatchFinallyNestedUsingRethrow_ExecutesIdentically(RuntimeProfile profile)
    {
        const string source = """
            using System;

            namespace VmEhFixture
            {
                public sealed class Tracker : IDisposable
                {
                    public static int DisposedCount;
                    public void Dispose() => DisposedCount++;
                }

                public static class EhProbe
                {
                    public static int Trace;

                    public static int CatchSpecific(int mode)
                    {
                        try
                        {
                            if (mode == 1)
                                throw new InvalidOperationException("bad-op");
                            if (mode == 2)
                                throw new ArgumentException("bad-arg");
                            return 42;
                        }
                        catch (InvalidOperationException ex)
                        {
                            return ex.Message.Length + 100;
                        }
                    }

                    public static int TryFinally(bool shouldThrow)
                    {
                        try
                        {
                            Trace += 1;
                            if (shouldThrow)
                                throw new InvalidOperationException("err");
                            return 7;
                        }
                        finally
                        {
                            Trace += 10;
                        }
                    }

                    public static int NestedFinallyInsideCatch(bool throwInner)
                    {
                        int sideEffect = 0;
                        try
                        {
                            try
                            {
                                sideEffect += 1;
                                if (throwInner)
                                    throw new InvalidOperationException("boom");
                            }
                            finally
                            {
                                sideEffect += 10;
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            sideEffect += 100;
                        }
                        return sideEffect;
                    }

                    public static int UsingTracker(bool shouldThrow)
                    {
                        using (var t = new Tracker())
                        {
                            if (shouldThrow)
                                throw new InvalidOperationException("dispose-on-throw");
                            return 55;
                        }
                    }

                    public static int OuterCatch(bool rethrow)
                    {
                        try
                        {
                            return InnerRethrow(rethrow);
                        }
                        catch (InvalidOperationException ex)
                        {
                            return ex.Message.Length + 1000;
                        }
                    }

                    public static int InnerRethrow(bool rethrow)
                    {
                        try
                        {
                            throw new InvalidOperationException("rethrow-ok");
                        }
                        catch (InvalidOperationException)
                        {
                            if (rethrow)
                                throw;
                            return 9;
                        }
                    }

                    public static string FinallyOverrideAndInnerCatch()
                    {
                        string log = "";
                        try
                        {
                            try
                            {
                                throw new InvalidOperationException("original");
                            }
                            finally
                            {
                                try
                                {
                                    throw new ArgumentException("inside");
                                }
                                catch (ArgumentException)
                                {
                                    log += "caught-in-finally;";
                                }
                                log += "finally-done;";
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            log += "outer-catch";
                        }
                        return log;
                    }

                    public static int FinallyThrowsEscapingException()
                    {
                        int mark = 0;
                        try
                        {
                            try
                            {
                                throw new InvalidOperationException("first");
                            }
                            finally
                            {
                                mark += 10;
                                throw new ArgumentException("second");
                            }
                        }
                        catch (ArgumentException)
                        {
                            mark += 200;
                        }
                        return mark;
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"VmEh_{profile}", source);
        var outputPath = Path.Combine(_dir, $"VmEh_{profile}.obf.dll");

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

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var run = vmType.FindMethod("Run").ShouldNotBeNull();
            var initEh = vmType.FindMethod("InitEh").ShouldNotBeNull();
            var cctor = vmType.FindStaticConstructor().ShouldNotBeNull();
            cctor.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == initEh).ShouldBeTrue();
            var hasEhStartsRva = vmType.Fields.Any(f => f.Name == "rva_ehStarts" && f.InitialValue is { Length: > 0 });
            var hasInlineEhStarts = cctor.Body.Instructions.Any(i => i.OpCode == OpCodes.Stelem_I4);
            (hasEhStartsRva || hasInlineEhStarts).ShouldBeTrue();
            var ehTable = vmType.Fields.Single(f => f.Name == "rva_ehTable").InitialValue!;
            ehTable.Length.ShouldBeGreaterThan(0);

            var probe = module.Types.Single(t => t.FullName == "VmEhFixture.EhProbe");
            foreach (var name in new[]
            {
                "CatchSpecific", "TryFinally", "NestedFinallyInsideCatch", "UsingTracker",
                "OuterCatch", "InnerRethrow", "FinallyOverrideAndInnerCatch", "FinallyThrowsEscapingException"
            })
            {
                probe.FindMethod(name)!.Body.Instructions
                    .Any(i => i.OpCode == OpCodes.Call && i.Operand == run)
                    .ShouldBeTrue($"{name} should be virtualized with EH support");
            }

            if (profile == RuntimeProfile.NativeAot)
                AssertVmTypeHasNoDynamicReflectionCalls(vmType);
        }

        var alc = new AssemblyLoadContext($"w5-eh-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var ehProbe = asm.GetType("VmEhFixture.EhProbe")!;
            var trackerType = asm.GetType("VmEhFixture.Tracker")!;
            var traceField = ehProbe.GetField("Trace")!;
            var disposedField = trackerType.GetField("DisposedCount")!;

            // catch matching + non-matching propagation
            ehProbe.GetMethod("CatchSpecific")!.Invoke(null, [0]).ShouldBe(42);
            ehProbe.GetMethod("CatchSpecific")!.Invoke(null, [1]).ShouldBe(106);
            var tie = Should.Throw<TargetInvocationException>(() =>
                ehProbe.GetMethod("CatchSpecific")!.Invoke(null, [2]));
            tie.InnerException.ShouldBeOfType<ArgumentException>();

            // try/finally on normal return and exception
            traceField.SetValue(null, 0);
            ehProbe.GetMethod("TryFinally")!.Invoke(null, [false]).ShouldBe(7);
            traceField.GetValue(null).ShouldBe(11);

            traceField.SetValue(null, 0);
            var finTie = Should.Throw<TargetInvocationException>(() =>
                ehProbe.GetMethod("TryFinally")!.Invoke(null, [true]));
            finTie.InnerException.ShouldBeOfType<InvalidOperationException>();
            traceField.GetValue(null).ShouldBe(11);

            // nested try/finally inside try/catch
            ehProbe.GetMethod("NestedFinallyInsideCatch")!.Invoke(null, [false]).ShouldBe(11);
            ehProbe.GetMethod("NestedFinallyInsideCatch")!.Invoke(null, [true]).ShouldBe(111);

            // using (IDisposable) normal + throw
            disposedField.SetValue(null, 0);
            ehProbe.GetMethod("UsingTracker")!.Invoke(null, [false]).ShouldBe(55);
            disposedField.GetValue(null).ShouldBe(1);

            disposedField.SetValue(null, 0);
            var useTie = Should.Throw<TargetInvocationException>(() =>
                ehProbe.GetMethod("UsingTracker")!.Invoke(null, [true]));
            useTie.InnerException.ShouldBeOfType<InvalidOperationException>();
            disposedField.GetValue(null).ShouldBe(1);

            // rethrow inside catch (cross-frame VM unwind)
            ehProbe.GetMethod("OuterCatch")!.Invoke(null, [false]).ShouldBe(9);
            ehProbe.GetMethod("OuterCatch")!.Invoke(null, [true]).ShouldBe(1010);

            // try/catch inside finally preserving outer exception & finally throwing replacing original
            ehProbe.GetMethod("FinallyOverrideAndInnerCatch")!.Invoke(null, null)
                .ShouldBe("caught-in-finally;finally-done;outer-catch");
            ehProbe.GetMethod("FinallyThrowsEscapingException")!.Invoke(null, null)
                .ShouldBe(210);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void VmEh_FaultHandler_RunsOnlyOnException_NotOnLeave()
    {
        var module = CreateModule("FaultEhTest");
        var lib = CreateStaticType(module, "FaultLib");
        var flagField = new FieldDefUser(
            "FaultRan",
            new FieldSig(module.CorLibTypes.Int32),
            dnlib.DotNet.FieldAttributes.Public | dnlib.DotNet.FieldAttributes.Static);
        lib.Fields.Add(flagField);

        var method = new MethodDefUser(
            "RunWithFault",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Boolean),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        lib.Methods.Add(method);

        var body = new CilBody { InitLocals = true, MaxStack = 8 };
        method.Body = body;
        var resLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(resLocal);

        var exCtor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            new TypeRefUser(module, "System", "InvalidOperationException", module.CorLibTypes.AssemblyRef));

        var tryStart = Instruction.Create(OpCodes.Ldarg_0);
        var noThrow = Instruction.Create(OpCodes.Ldc_I4, 99);
        var afterTry = Instruction.Create(OpCodes.Ldloc_0);
        var faultStart = Instruction.Create(OpCodes.Ldsfld, flagField);
        var faultEnd = Instruction.Create(OpCodes.Endfinally);

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, noThrow));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, exCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));
        body.Instructions.Add(noThrow);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

        body.Instructions.Add(faultStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, flagField));
        body.Instructions.Add(faultEnd);

        body.Instructions.Add(afterTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Fault)
        {
            TryStart = tryStart,
            TryEnd = faultStart,
            HandlerStart = faultStart,
            HandlerEnd = afterTry
        });
        body.UpdateInstructionOffsets();

        VmFixHarness.VirtualizeAndRun(module, "FaultLib", ["RunWithFault"], asm =>
        {
            var t = VmExecuteHarness.GetType(asm, "FaultLib");
            var field = t.GetField("FaultRan")!;
            var runMethod = t.GetMethod("RunWithFault")!;

            field.SetValue(null, 0);
            runMethod.Invoke(null, [false]).ShouldBe(99);
            field.GetValue(null).ShouldBe(0);

            field.SetValue(null, 0);
            var ex = Should.Throw<TargetInvocationException>(() => runMethod.Invoke(null, [true]));
            ex.InnerException.ShouldBeOfType<InvalidOperationException>();
            field.GetValue(null).ShouldBe(1);
            return null;
        });
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task VmEh_NestedFinallyReproAndAdvancedCases_ExecuteIdentically(RuntimeProfile profile)
    {
        const string source = """
            using System;

            namespace VmEhRegressionFixture
            {
                public static class AdvancedEhProbe
                {
                    public static int Trace;
                    public static string? CaughtOuterMessage;

                    public static int ReproNestedFinallyThrowsAndCaughtInsideOuterFinally()
                    {
                        int trace = 0;
                        try
                        {
                            try
                            {
                                throw new Exception("outer");
                            }
                            finally // F1
                            {
                                try
                                {
                                    try
                                    {
                                        throw new Exception("mid");
                                    }
                                    finally // F2
                                    {
                                        trace += 1;
                                        throw new InvalidOperationException("inner");
                                    }
                                }
                                catch (InvalidOperationException) // C2 inside F1
                                {
                                    trace += 10;
                                }
                            } // F1 endfinally -> must resume throwing outer Exception!
                        }
                        catch (Exception ex)
                        {
                            CaughtOuterMessage = ex.Message;
                            trace += 100;
                        }
                        return trace;
                    }

                    public static int ReproNestedFinallyCompletesNormallyAbortsOuterException()
                    {
                        int trace = 0;
                        try
                        {
                            try
                            {
                                throw new Exception("outer");
                            }
                            finally // F1
                            {
                                try
                                {
                                    try
                                    {
                                        throw new Exception("mid");
                                    }
                                    finally // F2 completes normally -> mid aborts F1 and outer!
                                    {
                                        trace += 1;
                                    }
                                }
                                catch (InvalidOperationException)
                                {
                                    trace += 10;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            CaughtOuterMessage = ex.Message;
                            trace += 100;
                        }
                        return trace;
                    }

                    public static int NormalReturnWithInnerFinallyCaughtInsideOuterFinally()
                    {
                        Trace = 0;
                        int Inner()
                        {
                            try
                            {
                                return 0;
                            }
                            finally // F1
                            {
                                try
                                {
                                    try
                                    {
                                        throw new Exception("mid");
                                    }
                                    finally // F2
                                    {
                                        Trace += 1;
                                        throw new InvalidOperationException("inner");
                                    }
                                }
                                catch (InvalidOperationException) // C2 inside F1
                                {
                                    Trace += 10;
                                }
                            } // F1 endfinally -> must resume normal return 0!
                        }

                        int r = Inner();
                        return r + Trace;
                    }

                    public static int NormalReturnAbortedWhenInnerFinallyEscapes()
                    {
                        Trace = 0;
                        try
                        {
                            try
                            {
                                return 0;
                            }
                            finally
                            {
                                try
                                {
                                    throw new Exception("mid");
                                }
                                finally
                                {
                                    Trace += 1;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            CaughtOuterMessage = ex.Message;
                            Trace += 100;
                            return Trace;
                        }
                    }

                    public static int LeaveExitsCatchInsideOuterFinally(bool shouldThrow)
                    {
                        int trace = 0;
                        try
                        {
                            try
                            {
                                trace += 1;
                                if (shouldThrow)
                                    throw new InvalidOperationException("boom");
                            }
                            catch (InvalidOperationException)
                            {
                                trace += 10;
                            }
                        }
                        finally
                        {
                            trace += 100;
                        }
                        return trace;
                    }

                    public static int LeaveSpanningThreeNestedFinallyBlocks(int flag)
                    {
                        int acc = 0;
                        for (int k = 0; k < 1; k++)
                        {
                            try
                            {
                                try
                                {
                                    try
                                    {
                                        acc = acc * 10 + 1;
                                        if (flag == 1)
                                            break; // single leave out of 3 finally blocks
                                        if (flag == 2)
                                            return 999; // single leave / ret out of 3 finally blocks
                                    }
                                    finally
                                    {
                                        acc = acc * 10 + 2;
                                    }
                                }
                                finally
                                {
                                    acc = acc * 10 + 3;
                                }
                            }
                            finally
                            {
                                acc = acc * 10 + 4;
                            }
                            acc = acc * 10 + 5;
                        }
                        return acc;
                    }

                    public static string ExerciseNestedCatchRethrowPair()
                    {
                        string log = "";
                        try
                        {
                            try
                            {
                                throw new InvalidOperationException("ex1");
                            }
                            catch (InvalidOperationException)
                            {
                                log += "c1-enter";
                                try
                                {
                                    try
                                    {
                                        throw new ArgumentException("ex2");
                                    }
                                    catch (ArgumentException)
                                    {
                                        log += "|c2-rethrow";
                                        throw; // rethrows ex2
                                    }
                                }
                                catch (ArgumentException innerCaught)
                                {
                                    log += "|mid:" + innerCaught.Message;
                                }
                                log += "|c1-rethrow";
                                throw; // must still rethrow ex1, NOT ex2!
                            }
                        }
                        catch (InvalidOperationException outerCaught)
                        {
                            log += "|outer:" + outerCaught.Message;
                        }
                        return log;
                    }

                    public static string NestedCatchInnerRethrowEscapesOuterCatch()
                    {
                        string log = "";
                        try
                        {
                            try
                            {
                                throw new InvalidOperationException("ex1");
                            }
                            catch (InvalidOperationException)
                            {
                                log += "c1";
                                try
                                {
                                    throw new ArgumentException("ex2");
                                }
                                catch (ArgumentException)
                                {
                                    log += "|c2-rethrow";
                                    throw; // escapes c1 directly!
                                }
                            }
                        }
                        catch (ArgumentException ex)
                        {
                            log += "|caught:" + ex.Message;
                        }
                        return log;
                    }

                    public static int CallVmCalleeUnwindsThroughOwnFinallyIntoCallerCatch()
                    {
                        Trace = 0;
                        try
                        {
                            CalleeWithFinallyAndNestedFinally();
                            return -1;
                        }
                        catch (InvalidOperationException ex)
                        {
                            return Trace * 1000 + ex.Message.Length;
                        }
                    }

                    private static void CalleeWithFinallyAndNestedFinally()
                    {
                        try
                        {
                            try
                            {
                                throw new Exception("callee-outer");
                            }
                            finally
                            {
                                Trace += 1;
                                try
                                {
                                    throw new InvalidOperationException("callee-mid");
                                }
                                finally
                                {
                                    Trace += 10;
                                }
                            }
                        }
                        finally
                        {
                            Trace += 100;
                        }
                    }

                    public static string UserExceptionWithVmFaultHelpLinkIsCaughtNormally()
                    {
                        try
                        {
                            throw new InvalidOperationException("user-payload") { HelpLink = "obfy:vmfault" };
                        }
                        catch (InvalidOperationException ex)
                        {
                            return ex.Message + "|" + ex.HelpLink;
                        }
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"VmEhReg_{profile}", source);
        var outputPath = Path.Combine(_dir, $"VmEhReg_{profile}.obf.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            Virtualization = { Enabled = true, MaxMethods = 64 },
            SymbolRenaming = { Enabled = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var run = vmType.FindMethod("Run").ShouldNotBeNull();
            var probe = module.Types.Single(t => t.FullName == "VmEhRegressionFixture.AdvancedEhProbe");
            foreach (var name in new[]
            {
                "ReproNestedFinallyThrowsAndCaughtInsideOuterFinally",
                "ReproNestedFinallyCompletesNormallyAbortsOuterException",
                "NormalReturnWithInnerFinallyCaughtInsideOuterFinally",
                "NormalReturnAbortedWhenInnerFinallyEscapes",
                "LeaveExitsCatchInsideOuterFinally",
                "LeaveSpanningThreeNestedFinallyBlocks",
                "ExerciseNestedCatchRethrowPair",
                "NestedCatchInnerRethrowEscapesOuterCatch",
                "CallVmCalleeUnwindsThroughOwnFinallyIntoCallerCatch",
                "CalleeWithFinallyAndNestedFinally",
                "UserExceptionWithVmFaultHelpLinkIsCaughtNormally"
            })
            {
                var targetMethod = probe.FindMethod(name)!;
                // Note: NormalReturnWithInnerFinallyCaughtInsideOuterFinally uses a C# local function compiled as a separate method;
                // both the parent and local function (when eligible) are covered.
                if (name != "NormalReturnWithInnerFinallyCaughtInsideOuterFinally")
                {
                    targetMethod.Body.Instructions
                        .Any(i => i.OpCode == OpCodes.Call && i.Operand == run)
                        .ShouldBeTrue($"{name} should be virtualized");
                }
            }

            if (profile == RuntimeProfile.NativeAot)
                AssertVmTypeHasNoDynamicReflectionCalls(vmType);
        }

        var alc = new AssemblyLoadContext($"w5-ehreg-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var probe = asm.GetType("VmEhRegressionFixture.AdvancedEhProbe")!;
            var caughtMsgField = probe.GetField("CaughtOuterMessage")!;

            caughtMsgField.SetValue(null, null);
            probe.GetMethod("ReproNestedFinallyThrowsAndCaughtInsideOuterFinally")!.Invoke(null, null).ShouldBe(111);
            caughtMsgField.GetValue(null).ShouldBe("outer");

            caughtMsgField.SetValue(null, null);
            probe.GetMethod("ReproNestedFinallyCompletesNormallyAbortsOuterException")!.Invoke(null, null).ShouldBe(101);
            caughtMsgField.GetValue(null).ShouldBe("mid");

            probe.GetMethod("NormalReturnWithInnerFinallyCaughtInsideOuterFinally")!.Invoke(null, null).ShouldBe(11);

            caughtMsgField.SetValue(null, null);
            probe.GetMethod("NormalReturnAbortedWhenInnerFinallyEscapes")!.Invoke(null, null).ShouldBe(101);
            caughtMsgField.GetValue(null).ShouldBe("mid");

            probe.GetMethod("LeaveExitsCatchInsideOuterFinally")!.Invoke(null, [false]).ShouldBe(101);
            probe.GetMethod("LeaveExitsCatchInsideOuterFinally")!.Invoke(null, [true]).ShouldBe(111);

            probe.GetMethod("LeaveSpanningThreeNestedFinallyBlocks")!.Invoke(null, [0]).ShouldBe(12345);
            probe.GetMethod("LeaveSpanningThreeNestedFinallyBlocks")!.Invoke(null, [1]).ShouldBe(1234);
            probe.GetMethod("LeaveSpanningThreeNestedFinallyBlocks")!.Invoke(null, [2]).ShouldBe(999);

            probe.GetMethod("ExerciseNestedCatchRethrowPair")!.Invoke(null, null)
                .ShouldBe("c1-enter|c2-rethrow|mid:ex2|c1-rethrow|outer:ex1");
            probe.GetMethod("NestedCatchInnerRethrowEscapesOuterCatch")!.Invoke(null, null)
                .ShouldBe("c1|c2-rethrow|caught:ex2");

            probe.GetMethod("CallVmCalleeUnwindsThroughOwnFinallyIntoCallerCatch")!.Invoke(null, null)
                .ShouldBe(111010); // Trace=111, "callee-mid".Length=10

            probe.GetMethod("UserExceptionWithVmFaultHelpLinkIsCaughtNormally")!.Invoke(null, null)
                .ShouldBe("user-payload|obfy:vmfault");
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task VmEh_NormalReturnInlineReproWithoutLocalFunction_VirtualizesAndReturns11()
    {
        const string source = """
            using System;

            namespace VmNormalReturnInline
            {
                public static class Probe
                {
                    public static int Trace;

                    public static int Run()
                    {
                        Trace = 0;
                        try
                        {
                            return 0;
                        }
                        finally
                        {
                            try
                            {
                                try
                                {
                                    throw new Exception("mid");
                                }
                                finally
                                {
                                    Trace += 1;
                                    throw new InvalidOperationException("inner");
                                }
                            }
                            catch (InvalidOperationException)
                            {
                                Trace += 10;
                            }
                        }
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "VmNormRetInline", source);
        var outputPath = Path.Combine(_dir, "VmNormRetInline.obf.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var vmType = module.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var run = vmType.FindMethod("Run").ShouldNotBeNull();
            var m = module.Types.Single(t => t.FullName == "VmNormalReturnInline.Probe").FindMethod("Run")!;
            m.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand == run).ShouldBeTrue();
        }

        var alc = new AssemblyLoadContext($"w5-norm-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var probe = asm.GetType("VmNormalReturnInline.Probe")!;
            probe.GetMethod("Run")!.Invoke(null, null).ShouldBe(0);
            probe.GetField("Trace")!.GetValue(null).ShouldBe(11);
        }
        finally
        {
            alc.Unload();
        }
    }

    // -------------------------------------------------------------------------
    // 3. Merged Superoperators (OBF-028 / OBF-038)
    // -------------------------------------------------------------------------

    [Fact]
    public void Superoperators_AllEightPatterns_EmitFusedOpcodesAndExecuteIdentically()
    {
        var module = CreateModule("SuperopsExec");
        var lib = CreateStaticType(module, "OpsLib");
        var method = new MethodDefUser(
            "ExerciseAll",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        lib.Methods.Add(method);

        var body = new CilBody { InitLocals = true, MaxStack = 8 };
        method.Body = body;
        var locSum = new Local(module.CorLibTypes.Int32);   // 0
        var locIdx = new Local(module.CorLibTypes.Int32);   // 1
        var locLimit = new Local(module.CorLibTypes.Int32); // 2
        var locTmp = new Local(module.CorLibTypes.Int32);   // 3
        body.Variables.Add(locSum);
        body.Variables.Add(locIdx);
        body.Variables.Add(locLimit);
        body.Variables.Add(locTmp);

        // LdcI4Stloc (locIdx = 0), LdcI4Stloc (locSum = 5)
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_5));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));

        // Ldarg0Ldarg1Add -> locLimit = arg0 + arg1
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_2));

        var loopCond = Instruction.Create(OpCodes.Ldloc_1);
        var loopBody = Instruction.Create(OpCodes.Ldloc_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCond));

        // loopBody: LdlocLdlocAdd (locSum + locIdx -> locSum), LdlocIncStloc (locIdx++)
        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_1));

        // loopCond: LdlocLdlocBlt (locIdx < locLimit -> loopBody)
        body.Instructions.Add(loopCond);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        // LdlocLdcI4Add (locSum + 7 -> locTmp)
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_7));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_3));

        // LdargLdcI4Add (arg2 + 9 -> locSum)
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 9));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));

        // LdlocLdcI4Blt (if locTmp < 100 goto earlyRet)
        var earlyRet = Instruction.Create(OpCodes.Ldloc_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 100));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, earlyRet));

        // Else return locTmp + locSum
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(earlyRet);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, new Dictionary<MethodDef, int>(), tables, out var encoded, out var reason)
            .ShouldBeTrue(reason);

        var opcodes = WalkOpcodes(encoded);
        opcodes.ShouldContain((byte)VmOp.LdcI4Stloc);
        opcodes.ShouldContain((byte)VmOp.Ldarg0Ldarg1Add);
        opcodes.ShouldContain((byte)VmOp.LdlocLdlocAdd);
        opcodes.ShouldContain((byte)VmOp.LdlocIncStloc);
        opcodes.ShouldContain((byte)VmOp.LdlocLdlocBlt);
        opcodes.ShouldContain((byte)VmOp.LdlocLdcI4Add);
        opcodes.ShouldContain((byte)VmOp.LdargLdcI4Add);
        opcodes.ShouldContain((byte)VmOp.LdlocLdcI4Blt);

        static int Expected(int a, int b, int c)
        {
            var limit = a + b;
            var sum = 5;
            for (var i = 0; i < limit; i++)
                sum += i;
            var tmp = sum + 7;
            var s = c + 9;
            return tmp < 100 ? s + tmp + 1 : tmp + s;
        }

        VmFixHarness.VirtualizeAndRun(module, "OpsLib", ["ExerciseAll"], asm =>
        {
            var mi = VmExecuteHarness.GetType(asm, "OpsLib").GetMethod("ExerciseAll")!;
            mi.Invoke(null, [2, 3, 4]).ShouldBe(Expected(2, 3, 4));     // limit=5, sum=15, tmp=22 < 100
            mi.Invoke(null, [10, 5, 1]).ShouldBe(Expected(10, 5, 1));   // limit=15, sum=110, tmp=117 >= 100
            mi.Invoke(null, [0, 0, -5]).ShouldBe(Expected(0, 0, -5));   // 0 iterations
            return null;
        });
    }

    [Fact]
    public void Superoperators_CSharpLoop_EmitsFusedOpcodes_AndMatchesClr()
    {
        const string source = """
            public static class LoopLib
            {
                public static int SumToN(int n, int offset)
                {
                    int sum = 0;
                    int limit = n + offset;
                    for (int i = 0; i < limit; i++)
                        sum += i;
                    return sum + offset;
                }
            }
            """;

        foreach (var opt in new[] { OptimizationLevel.Debug, OptimizationLevel.Release })
        {
            using var probe = VmFixHarness.Compile(source, opt);
            var method = VmFixHarness.Find(probe, "LoopLib", "SumToN");
            VmEncoder.TryEncode(method, new Dictionary<MethodDef, int>(), new VmMemberTables(), out var code, out var reason)
                .ShouldBeTrue(reason);

            var ops = WalkOpcodes(code);
            if (opt == OptimizationLevel.Debug)
            {
                ops.ShouldContain((byte)VmOp.LdcI4Stloc);
                ops.ShouldContain((byte)VmOp.LdlocLdlocAdd);
                ops.ShouldContain((byte)VmOp.LdlocIncStloc);
            }
            else
            {
                ops.ShouldContain((byte)VmOp.LdlocLdlocBlt);
            }

            foreach (var (n, off) in new[] { (0, 3), (1, 10), (10, -5), (100, 7) })
            {
                var expected = Enumerable.Range(0, Math.Max(0, n + off)).Sum() + off;
                VmFixHarness.RunOnce(source, opt, "LoopLib", "SumToN", n, off).ShouldBe(expected);
            }
        }
    }

    [Fact]
    public void Superoperators_DoesNotFuseAcrossBranchTargetOrLargeImm()
    {
        var module = CreateModule("NoFuseBoundary");
        var lib = CreateStaticType(module, "BoundaryLib");
        var branchMethod = new MethodDefUser(
            "MidTarget",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        lib.Methods.Add(branchMethod);

        // Push 5 and branch directly into Ldarg_1 inside what otherwise looks like Ldarg_0 + Ldarg_1 + Add.
        var body = new CilBody { MaxStack = 8 };
        branchMethod.Body = body;
        var midTarget = Instruction.Create(OpCodes.Ldarg_1);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_5));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, midTarget));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(midTarget);
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();

        VmEncoder.TryEncode(branchMethod, new Dictionary<MethodDef, int>(), new VmMemberTables(), out var branchCode, out var r1)
            .ShouldBeTrue(r1);
        WalkOpcodes(branchCode).ShouldNotContain((byte)VmOp.Ldarg0Ldarg1Add);

        // Non-trivial immediate 128 (> 127) must route to ConstantPool rather than LdcI4Stloc.
        var poolConstMethod = new MethodDefUser(
            "LargeConstLocal",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        lib.Methods.Add(poolConstMethod);

        var body2 = new CilBody { InitLocals = true, MaxStack = 8 };
        poolConstMethod.Body = body2;
        body2.Variables.Add(new Local(module.CorLibTypes.Int32));
        body2.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, 128));
        body2.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        body2.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        body2.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body2.UpdateInstructionOffsets();

        var tables2 = new VmMemberTables();
        VmEncoder.TryEncode(poolConstMethod, new Dictionary<MethodDef, int>(), tables2, out var poolCode, out var r2)
            .ShouldBeTrue(r2);
        var ops2 = WalkOpcodes(poolCode);
        ops2.ShouldNotContain((byte)VmOp.LdcI4Stloc);
        ops2.ShouldContain((byte)VmOp.LdcI4Pool);
        tables2.ConstantPool.ShouldContain(128L);

        VmFixHarness.VirtualizeAndRun(module, "BoundaryLib", ["MidTarget", "LargeConstLocal"], asm =>
        {
            var t = VmExecuteHarness.GetType(asm, "BoundaryLib");
            t.GetMethod("MidTarget")!.Invoke(null, [100, 20]).ShouldBe(25);
            t.GetMethod("LargeConstLocal")!.Invoke(null, null).ShouldBe(128);
            return null;
        });
    }

    [Fact]
    public void Superoperators_LongFloatDoubleLocalsAndArgs_EmitFusedOpcodesAndMatchClr()
    {
        var module = CreateModule("SuperopsTyped");
        var lib = CreateStaticType(module, "TypedOps");

        // 1. Long args + long locals: Ldarg0Ldarg1Add, LdlocLdlocAdd, LdlocLdlocBlt
        var longMethod = new MethodDefUser(
            "LongOps",
            MethodSig.CreateStatic(module.CorLibTypes.Int64, module.CorLibTypes.Int64, module.CorLibTypes.Int64),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        lib.Methods.Add(longMethod);

        var lBody = new CilBody { InitLocals = true, MaxStack = 8 };
        longMethod.Body = lBody;
        lBody.Variables.Add(new Local(module.CorLibTypes.Int64)); // loc0
        lBody.Variables.Add(new Local(module.CorLibTypes.Int64)); // loc1
        var longElse = Instruction.Create(OpCodes.Ldloc_0);
        // loc0 = arg0 + arg1 (Ldarg0Ldarg1Add)
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Add));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        // loc1 = arg1
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Stloc_1));
        // if (loc0 < loc1) goto longElse (LdlocLdlocBlt)
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_1));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Blt, longElse));
        // return loc0 + loc1 (LdlocLdlocAdd)
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_1));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Add));
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        lBody.Instructions.Add(longElse);
        lBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        lBody.UpdateInstructionOffsets();

        // 2. Float + Double mixed args and locals: Ldarg0Ldarg1Add, LdlocLdlocAdd, LdlocLdlocBlt (incl. NaN)
        var doubleMethod = new MethodDefUser(
            "FloatDoubleOps",
            MethodSig.CreateStatic(module.CorLibTypes.Double, module.CorLibTypes.Single, module.CorLibTypes.Double),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        lib.Methods.Add(doubleMethod);

        var dBody = new CilBody { InitLocals = true, MaxStack = 8 };
        doubleMethod.Body = dBody;
        dBody.Variables.Add(new Local(module.CorLibTypes.Double)); // loc0
        dBody.Variables.Add(new Local(module.CorLibTypes.Single)); // loc1
        var dblElse = Instruction.Create(OpCodes.Ldloc_0);
        // loc0 = (double)arg0 + arg1 (Ldarg0Ldarg1Add with R4 + R8 widening)
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Add));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        // loc1 = arg0
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Stloc_1));
        // if (loc0 < (double)loc1) goto dblElse (LdlocLdlocBlt with R8 + R4 widening)
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_1));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Blt, dblElse));
        // return loc0 + (double)loc1 (LdlocLdlocAdd with R8 + R4 widening)
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc_1));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Add));
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        dBody.Instructions.Add(dblElse);
        dBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        dBody.UpdateInstructionOffsets();

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(longMethod, new Dictionary<MethodDef, int>(), tables, out var longCode, out var rLong)
            .ShouldBeTrue(rLong);
        var longOps = WalkOpcodes(longCode);
        longOps.ShouldContain((byte)VmOp.Ldarg0Ldarg1Add);
        longOps.ShouldContain((byte)VmOp.LdlocLdlocBlt);
        longOps.ShouldContain((byte)VmOp.LdlocLdlocAdd);

        VmEncoder.TryEncode(doubleMethod, new Dictionary<MethodDef, int>(), tables, out var dblCode, out var rDbl)
            .ShouldBeTrue(rDbl);
        var dblOps = WalkOpcodes(dblCode);
        dblOps.ShouldContain((byte)VmOp.Ldarg0Ldarg1Add);
        dblOps.ShouldContain((byte)VmOp.LdlocLdlocBlt);
        dblOps.ShouldContain((byte)VmOp.LdlocLdlocAdd);

        VmFixHarness.VirtualizeAndRun(module, "TypedOps", ["LongOps", "FloatDoubleOps"], asm =>
        {
            var t = VmExecuteHarness.GetType(asm, "TypedOps");
            var lmi = t.GetMethod("LongOps")!;
            lmi.Invoke(null, [0x100000000L, 0x200000000L]).ShouldBe(0x500000000L);
            lmi.Invoke(null, [-10L, 3L]).ShouldBe(-7L); // loc0 (-7) < loc1 (3) -> returns loc0

            var dmi = t.GetMethod("FloatDoubleOps")!;
            dmi.Invoke(null, [1.5f, 2.25d]).ShouldBe((1.5f + 2.25d) + 1.5f);
            dmi.Invoke(null, [2.5f, -1.0d]).ShouldBe(2.5f - 1.0d); // loc0 (1.5) < loc1 (2.5) -> returns loc0
            double.IsNaN((double)dmi.Invoke(null, [1.5f, double.NaN])!).ShouldBeTrue();
            return null;
        });
    }

    [Fact]
    public void VmMemberTables_AddType_CapsBeforeNoCatchTypeSentinel()
    {
        var module = CreateModule("TypeCap");
        var objRef = module.CorLibTypes.Object.TypeDefOrRef;
        var tables = new VmMemberTables();

        for (var i = 0; i < VmEhClause.NoCatchType; i++)
        {
            var idx = tables.AddType(new TypeDefUser("Ns", $"T{i}", objRef));
            idx.ShouldBe((ushort)i);
            idx.ShouldNotBe(VmEhClause.NoCatchType);
        }

        Should.Throw<VmMemberTableOverflowException>(() =>
            tables.AddType(new TypeDefUser("Ns", "OverflowType", objRef)));
    }

    [Fact]
    public void VmPools_OverflowHeaderCount_FailsCleanlyInInitPools()
    {
        var module = CreateModule("PoolOverflowHeader");
        var lib = CreateStaticType(module, "Probe");
        var method = new MethodDefUser(
            "Constant",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            CilMethodImplAttributes.IL,
            CilMethodAttributes.Public | CilMethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        lib.Methods.Add(method);

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, new Dictionary<MethodDef, int>(), tables, out var code, out var reason)
            .ShouldBeTrue(reason);

        var identity = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var xorKey = new byte[8];
        VmSeed.Apply(code, identity, xorKey);

        // strCount = 0x40000001: 4 + strCount * 4 overflows 32-bit int to 8, which would falsely pass naive bounds checks.
        var badStrPool = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(badStrPool, 0x40000001);

        var context = PipelineContext.ForAssembly(module, new ObfySettings());
        var vmType = VmImporter.Import(
            context, code, [0], identity, xorKey,
            tables.Methods, tables.Fields, tables.Types,
            [module.CorLibTypes.Int32.ToTypeDefOrRef()],
            strPoolBlob: badStrPool,
            constPoolBlob: Array.Empty<byte>(),
            poolKey: new byte[32]);
        VmImporter.WriteStub(method, vmType.FindMethod("Run")!, 0);

        var tie = Should.Throw<TypeInitializationException>(() =>
            VmExecuteHarness.Invoke(module, "Probe", "Constant"));
        tie.InnerException.ShouldBeOfType<ArgumentException>();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static List<byte> WalkOpcodes(byte[] bytecode)
    {
        var list = new List<byte>();
        var ip = 0;
        while (ip < bytecode.Length)
        {
            list.Add(bytecode[ip]);
            ip += VmIsa.EncodedSize(bytecode, ip);
        }
        return list;
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    private static ModuleDefUser CreateModule(string name)
    {
        var module = new ModuleDefUser(name, Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser(name, new Version(1, 0, 0, 0)).Modules.Add(module);
        return module;
    }

    private static TypeDefUser CreateStaticType(ModuleDef module, string name)
    {
        var type = new TypeDefUser(UTF8String.Empty, name, module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = CilTypeAttributes.Public | CilTypeAttributes.Class
        };
        module.Types.Add(type);
        return type;
    }

    private static object? LoadAndInvoke(string assemblyPath, string typeName, string methodName, params object?[] args)
    {
        var alc = new AssemblyLoadContext($"w5-run-{Guid.NewGuid():N}", isCollectible: true);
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

    private static int GetMethodIlStartFileOffset(ModuleDefMD module, byte[] peBytes, MethodDef method)
    {
        var rvaOffset = (int)module.Metadata.PEImage.ToFileOffset(method.RVA);
        var flags = peBytes[rvaOffset];
        var headerBytes = (flags & 0x03) == 0x03 ? ((peBytes[rvaOffset + 1] >> 4) * 4) : 1;
        return rvaOffset + headerBytes;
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
                    forbidden.Contains(key).ShouldBeFalse($"{method.FullName} must not call {key}");
                }
            }
        }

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
}
