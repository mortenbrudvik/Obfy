using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Autofac;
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
using Xunit;

namespace Obfy.Tests;

public class Wave9AntiTamperAndStatelessConstantsTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("ObfyWave9");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    #region Helpers

    private static void WriteRuntimeConfig(string assemblyPath)
    {
        var configPath = Path.ChangeExtension(assemblyPath, ".runtimeconfig.json");
        var version = Environment.Version;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{version.Major}}.{{version.Minor}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{version.Major}}.{{version.Minor}}.0"
                }
              }
            }
            """;
        File.WriteAllText(configPath, json);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunDotNetCapture(string exePath, string args = "")
    {
        WriteRuntimeConfig(exePath);
        var psi = new ProcessStartInfo("dotnet", string.IsNullOrEmpty(args) ? $"\"{exePath}\"" : $"\"{exePath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000).ShouldBeTrue("Child process timed out.");
        return (proc.ExitCode, stdout, stderr);
    }

    private static T WithLoadedAssembly<T>(string path, Func<Assembly, T> body)
    {
        var alc = new AssemblyLoadContext($"Wave9_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            return body(alc.LoadFromAssemblyPath(path));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static int GetMethodIlStartFileOffset(byte[] peBytes, MethodDef method)
    {
        var rvaOffset = MethodBodyPeEncryptor.RvaToOffset(peBytes, (uint)method.RVA);
        rvaOffset.ShouldBeGreaterThan(0);
        MethodBodyPeEncryptor.TryReadMethodBodyLayout(peBytes, rvaOffset, out var headerSize, out _).ShouldBeTrue();
        return rvaOffset + headerSize;
    }

    private static string FormatByteLiteralList(byte[] bytes) =>
        string.Join(", ", bytes.Select(b => $"0x{b:X2}"));

    private static int CountOccurrences(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        var count = 0;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.Slice(i, needle.Length).SequenceEqual(needle))
                count++;
        }

        return count;
    }

    #endregion

    #region OBF-006: Per-Build Marker & Metadata/RVA Blob Resolution

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AntiTamper_WithLiteralMagicAndBridgeMagicInUserRvaFields_ObfuscatesExecutesAndFailsOnTamper(
        bool fullProtectionWithRenaming)
    {
        var magicLiterals = FormatByteLiteralList(AssemblyHashComputer.Magic);
        var bridgeLiterals = FormatByteLiteralList(AssemblyHashComputer.BridgeMagic);

        var libSource = $$"""
            using System;

            public static class MagicCarrier
            {
                public static ReadOnlySpan<byte> GetUserMagic() => new byte[]
                {
                    {{magicLiterals}},
                    0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88,
                    0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x00,
                    0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80,
                    0x90, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0, 0x01
                };

                public static ReadOnlySpan<byte> GetUserBridgeMagic() => new byte[]
                {
                    {{bridgeLiterals}},
                    0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6, 0x07, 0x18,
                    0x29, 0x3A, 0x4B, 0x5C, 0x6D, 0x7E, 0x8F, 0x90,
                    0x01, 0x12, 0x23, 0x34, 0x45, 0x56, 0x67, 0x78,
                    0x89, 0x9A, 0xAB, 0xBC, 0xCD, 0xDE, 0xEF, 0xF1
                };

                public static string VerifyPayload()
                {
                    var m = GetUserMagic();
                    var b = GetUserBridgeMagic();
                    return $"MAGIC={Convert.ToHexString(m[..16])}|BRIDGE={Convert.ToHexString(b[..16])}|SECRET=OBFY-WAVE9-AT-OK";
                }
            }
            """;

        const string runnerSource = """
            using System;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("w9-at", isCollectible: true);
                    var asm = alc.LoadFromAssemblyPath(args[0]);
                    foreach (var t in asm.GetTypes())
                    {
                        var method = t.GetMethod("VerifyPayload");
                        if (method != null)
                        {
                            Console.WriteLine((string)method.Invoke(null, null)!);
                            return 0;
                        }
                    }
                    return 2;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"MagicCarrier_{fullProtectionWithRenaming}", libSource);
        var outputPath = Path.Combine(_dir, $"MagicCarrier_{fullProtectionWithRenaming}.obf.dll");
        var tamperedPath = Path.Combine(_dir, $"MagicCarrier_{fullProtectionWithRenaming}.tampered.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, $"MagicRunner_{fullProtectionWithRenaming}", runnerSource);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;
        if (fullProtectionWithRenaming)
        {
            settings.StringEncryption.Enabled = true;
            settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.RenameFields = true;
            settings.SymbolRenaming.RenameNamespaces = true;
            settings.SymbolRenaming.PreservePublicApi = true;
        }

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var pipeResult = await pipeline.ExecuteAsync(context);
        pipeResult.Success.ShouldBeTrue(pipeResult.ErrorMessage);

        context.AntiTamperMetadata.ShouldNotBeNull();
        context.AntiTamperMetadata!.BlobField.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker!.Length.ShouldBe(AssemblyHashComputer.MagicSize);
        context.AntiTamperMetadata.IsIntegrityBridge.ShouldBe(fullProtectionWithRenaming);

        await processor.SaveAsync(context, outputPath);

        var obfBytes = await File.ReadAllBytesAsync(outputPath);
        var hashOffset = AssemblyHashComputer.FindHashOffsetByMetadata(obfBytes, out var hasBridge);
        hashOffset.ShouldBeGreaterThan(0);
        hasBridge.ShouldBe(fullProtectionWithRenaming);
        obfBytes.AsSpan(hashOffset - AssemblyHashComputer.MagicSize, AssemblyHashComputer.MagicSize)
            .SequenceEqual(context.AntiTamperMetadata.Marker)
            .ShouldBeTrue();

        var storedHash = obfBytes.AsSpan(hashOffset, AssemblyHashComputer.HashSize).ToArray();
        AssemblyHashComputer.ComputeIntegrityHash(obfBytes, hashOffset, hasBridge).ShouldBe(storedHash);

        using (var obfMod = ModuleDefMD.Load(obfBytes))
        {
            ProtectedInputGuard.ContainsInjectedHelpers(obfMod).ShouldBeTrue();
        }

        // Untampered execution works and user Magic/BridgeMagic RVA fields remain uncorrupted.
        var (okExit, okOut, okErr) = RunDotNetCapture(runnerPath, $"\"{outputPath}\"");
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain($"MAGIC={Convert.ToHexString(AssemblyHashComputer.Magic)}");
        okOut.ShouldContain($"BRIDGE={Convert.ToHexString(AssemblyHashComputer.BridgeMagic)}");
        okOut.ShouldContain("SECRET=OBFY-WAVE9-AT-OK");

        // Mutating a PE byte inside the assembly's code/IL triggers FailFast on execution.
        var tamperedBytes = obfBytes.ToArray();
        using (var obfMod = ModuleDefMD.Load(tamperedBytes))
        {
            var verifyPayload = obfMod.GetTypes()
                .SelectMany(t => t.Methods)
                .Single(m => m.Name == "VerifyPayload");
            var ilStart = GetMethodIlStartFileOffset(tamperedBytes, verifyPayload);
            tamperedBytes[ilStart] ^= 0x01;
        }
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var (tamperExit, _, tamperErr) = RunDotNetCapture(runnerPath, $"\"{tamperedPath}\"");
        tamperExit.ShouldNotBe(0);
        tamperErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
    }

    [Fact]
    public async Task AntiTamper_TwoConsecutiveBuilds_ProduceDistinctMarkersAndNoContiguousStaticMagic()
    {
        const string source = """
            public static class TwoBuildTarget
            {
                public static int Value() => 42;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "TwoBuildTarget", source);
        var outA = Path.Combine(_dir, "TwoBuildTarget.A.dll");
        var outB = Path.Combine(_dir, "TwoBuildTarget.B.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();

        var ctxA = await processor.LoadAsync(inputPath, settings);
        (await pipeline.ExecuteAsync(ctxA)).Success.ShouldBeTrue();
        var markerA = ctxA.AntiTamperMetadata!.Marker!.ToArray();
        await processor.SaveAsync(ctxA, outA);

        var ctxB = await processor.LoadAsync(inputPath, settings);
        (await pipeline.ExecuteAsync(ctxB)).Success.ShouldBeTrue();
        var markerB = ctxB.AntiTamperMetadata!.Marker!.ToArray();
        await processor.SaveAsync(ctxB, outB);

        markerA.ShouldNotBe(markerB);
        markerA.ShouldNotBe(AssemblyHashComputer.Magic);
        markerA.ShouldNotBe(AssemblyHashComputer.BridgeMagic);
        markerB.ShouldNotBe(AssemblyHashComputer.Magic);
        markerB.ShouldNotBe(AssemblyHashComputer.BridgeMagic);

        var bytesA = await File.ReadAllBytesAsync(outA);
        var bytesB = await File.ReadAllBytesAsync(outB);

        // Neither PE embeds static Magic/BridgeMagic, and each per-build marker occurs only once (in _blob).
        bytesA.AsSpan().IndexOf(AssemblyHashComputer.Magic).ShouldBe(-1);
        bytesA.AsSpan().IndexOf(AssemblyHashComputer.BridgeMagic).ShouldBe(-1);
        bytesB.AsSpan().IndexOf(AssemblyHashComputer.Magic).ShouldBe(-1);
        bytesB.AsSpan().IndexOf(AssemblyHashComputer.BridgeMagic).ShouldBe(-1);

        CountOccurrences(bytesA, markerA).ShouldBe(1);
        CountOccurrences(bytesB, markerB).ShouldBe(1);

        AssemblyHashComputer.FindHashOffsetByMetadata(bytesA).ShouldBeGreaterThan(0);
        AssemblyHashComputer.FindHashOffset(bytesA).ShouldBe(AssemblyHashComputer.FindHashOffsetByMetadata(bytesA));
        AssemblyHashComputer.FindHashOffsetByMetadata(bytesB).ShouldBeGreaterThan(0);
        AssemblyHashComputer.FindHashOffset(bytesB).ShouldBe(AssemblyHashComputer.FindHashOffsetByMetadata(bytesB));
    }

    [Fact]
    public async Task AntiTamper_WithAntiMetadataAnalysisRenamingAndStringEncryption_ResolvesBlobExecutesAndFailsOnTamper()
    {
        const string libSource = """
            public static class HardenedTarget
            {
                private static string Secret() => "OBFY-WAVE9-META-AT-OK";
                public static string VerifyPayload() => Secret() + ":42";
            }
            """;

        const string runnerSource = """
            using System;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("w9-meta-at", isCollectible: true);
                    var asm = alc.LoadFromAssemblyPath(args[0]);
                    foreach (var t in asm.GetTypes())
                    {
                        var method = t.GetMethod("VerifyPayload");
                        if (method != null)
                        {
                            Console.WriteLine((string)method.Invoke(null, null)!);
                            return 0;
                        }
                    }
                    return 2;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "HardenedMetaAt", libSource);
        var outputPath = Path.Combine(_dir, "HardenedMetaAt.obf.dll");
        var tamperedPath = Path.Combine(_dir, "HardenedMetaAt.tampered.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "HardenedMetaAtRunner", runnerSource);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiMetadataAnalysis = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.PreservePublicApi = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var postProcessors = container.Resolve<IEnumerable<IPePostProcessor>>().ToList();
        var antiMetaOrder = postProcessors.Single(p => p is AntiMetadataPePostProcessor).Order;
        var antiTamperOrder = postProcessors.Single(p => p is AntiTamperPePostProcessor).Order;
        antiMetaOrder.ShouldBe(15);
        antiTamperOrder.ShouldBe(20);
        antiMetaOrder.ShouldBeLessThan(antiTamperOrder);

        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var pipeResult = await pipeline.ExecuteAsync(context);
        pipeResult.Success.ShouldBeTrue(pipeResult.ErrorMessage);

        context.AntiTamperMetadata.ShouldNotBeNull();
        context.AntiTamperMetadata!.BlobField.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker!.Length.ShouldBe(AssemblyHashComputer.MagicSize);
        context.AntiTamperMetadata.IsIntegrityBridge.ShouldBeTrue();

        await processor.SaveAsync(context, outputPath);

        var obfBytes = await File.ReadAllBytesAsync(outputPath);
        var hashOffset = AssemblyHashComputer.FindHashOffsetByMetadata(obfBytes, out var hasBridge);
        hashOffset.ShouldBeGreaterThan(0);
        hasBridge.ShouldBeTrue();
        obfBytes.AsSpan(hashOffset - AssemblyHashComputer.MagicSize, AssemblyHashComputer.MagicSize)
            .SequenceEqual(context.AntiTamperMetadata.Marker)
            .ShouldBeTrue();

        var storedHash = obfBytes.AsSpan(hashOffset, AssemblyHashComputer.HashSize).ToArray();
        AssemblyHashComputer.ComputeIntegrityHash(obfBytes, hashOffset, hasBridge).ShouldBe(storedHash);

        using (var obfMod = ModuleDefMD.Load(obfBytes))
        {
            ProtectedInputGuard.ContainsInjectedHelpers(obfMod).ShouldBeTrue();
        }

        var (okExit, okOut, okErr) = RunDotNetCapture(runnerPath, $"\"{outputPath}\"");
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain("OBFY-WAVE9-META-AT-OK:42");

        var tamperedBytes = obfBytes.ToArray();
        using (var obfMod = ModuleDefMD.Load(tamperedBytes))
        {
            var verifyPayload = obfMod.GetTypes()
                .SelectMany(t => t.Methods)
                .Single(m => m.Name == "VerifyPayload");
            var ilStart = GetMethodIlStartFileOffset(tamperedBytes, verifyPayload);
            tamperedBytes[ilStart] ^= 0x01;
        }
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var (tamperExit, _, tamperErr) = RunDotNetCapture(runnerPath, $"\"{tamperedPath}\"");
        tamperExit.ShouldNotBe(0);
        tamperErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
    }

    #endregion

    #region OBF-019: Stateless Zero-Allocation Constant Cipher & Int64 MBA

    [Fact]
    public async Task ConstantEncryption_DefaultXor_UsesStatelessCipherWithZeroHeapAllocationsAndBitExactRoundtrip()
    {
        const string source = """
            using System;

            public static class EdgeConstants
            {
                public static int Warmup() => 777777;

                public static int GetZero() => 0;
                public static int GetMinusOne() => -1;
                public static int GetIntMin() => int.MinValue;
                public static int GetIntMax() => int.MaxValue;
                public static int LoopSum(int n)
                {
                    int acc = 0;
                    for (int i = 0; i < n; i++)
                        acc = unchecked(acc + 0x13572468);
                    return acc;
                }

                public static long GetLongMin() => long.MinValue;
                public static long GetLongMax() => long.MaxValue;
                public static long GetLongHex() => 0x123456789ABCDEF0L;

                public static float GetNegZeroF() => -0.0f;
                public static float GetNaNF() => float.NaN;
                public static float GetPosInfF() => float.PositiveInfinity;
                public static float GetPiF() => 3.14159f;

                public static double GetNegZeroD() => -0.0d;
                public static double GetNaND() => double.NaN;
                public static double GetNegInfD() => double.NegativeInfinity;
                public static double GetPiD() => Math.PI;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "StatelessEdgeLib", source);
        var outputPath = Path.Combine(_dir, "StatelessEdgeLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.ConstantEncryption.IntegerThreshold = 0;
        settings.ConstantEncryption.LongThreshold = 0;
        settings.ConstantEncryption.SkipCommonFloats = false;
        settings.ConstantEncryption.SkipCommonDoubles = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(10);

        using (var mod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            var decryptor = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<ConstantDecryptor>");
            decryptor.FindField("_d").ShouldBeNull();
            decryptor.FindField("_cm").ShouldBeNull();
            decryptor.FindField("_ci").ShouldBeNull();
            decryptor.FindField("_cl").ShouldBeNull();
            decryptor.FindField("_cf").ShouldBeNull();
            decryptor.FindField("_cd").ShouldBeNull();
            decryptor.FindMethod("D").ShouldBeNull();
            decryptor.Fields.Any(f => f.HasFieldRVA).ShouldBeFalse();

            decryptor.FindField("_k").ShouldNotBeNull();
            decryptor.FindField("_x").ShouldNotBeNull();
            decryptor.Fields.Count(f => f.FieldSig.Type.ElementType == ElementType.U8).ShouldBe(4);

            var dInt = decryptor.FindMethod("DecryptInt32").ShouldNotBeNull();
            var dLong = decryptor.FindMethod("DecryptInt64").ShouldNotBeNull();
            var dFloat = decryptor.FindMethod("DecryptSingle").ShouldNotBeNull();
            var dDouble = decryptor.FindMethod("DecryptDouble").ShouldNotBeNull();
            dInt.MethodSig.Params.Count.ShouldBe(2);
            dLong.MethodSig.Params.Count.ShouldBe(2);
            dFloat.MethodSig.Params.Count.ShouldBe(2);
            dDouble.MethodSig.Params.Count.ShouldBe(2);
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("EdgeConstants")!;
            var warmup = t.GetMethod("Warmup")!.CreateDelegate<Func<int>>();
            var getZero = t.GetMethod("GetZero")!.CreateDelegate<Func<int>>();
            var getMinusOne = t.GetMethod("GetMinusOne")!.CreateDelegate<Func<int>>();
            var getIntMin = t.GetMethod("GetIntMin")!.CreateDelegate<Func<int>>();
            var getIntMax = t.GetMethod("GetIntMax")!.CreateDelegate<Func<int>>();
            var loopSum = t.GetMethod("LoopSum")!.CreateDelegate<Func<int, int>>();

            var getLongMin = t.GetMethod("GetLongMin")!.CreateDelegate<Func<long>>();
            var getLongMax = t.GetMethod("GetLongMax")!.CreateDelegate<Func<long>>();
            var getLongHex = t.GetMethod("GetLongHex")!.CreateDelegate<Func<long>>();

            var getNegZeroF = t.GetMethod("GetNegZeroF")!.CreateDelegate<Func<float>>();
            var getNaNF = t.GetMethod("GetNaNF")!.CreateDelegate<Func<float>>();
            var getPosInfF = t.GetMethod("GetPosInfF")!.CreateDelegate<Func<float>>();
            var getPiF = t.GetMethod("GetPiF")!.CreateDelegate<Func<float>>();

            var getNegZeroD = t.GetMethod("GetNegZeroD")!.CreateDelegate<Func<double>>();
            var getNaND = t.GetMethod("GetNaND")!.CreateDelegate<Func<double>>();
            var getNegInfD = t.GetMethod("GetNegInfD")!.CreateDelegate<Func<double>>();
            var getPiD = t.GetMethod("GetPiD")!.CreateDelegate<Func<double>>();

            // Trigger <ConstantDecryptor>..cctor once, then measure cold calls to every constant type!
            warmup().ShouldBe(777777);

            var b0 = GC.GetAllocatedBytesForCurrentThread();
            var rIntMin = getIntMin();
            var coldAllocI = GC.GetAllocatedBytesForCurrentThread() - b0;

            var b1 = GC.GetAllocatedBytesForCurrentThread();
            var rLongHex = getLongHex();
            var coldAllocL = GC.GetAllocatedBytesForCurrentThread() - b1;

            var b2 = GC.GetAllocatedBytesForCurrentThread();
            var rNegZeroF = getNegZeroF();
            var coldAllocF = GC.GetAllocatedBytesForCurrentThread() - b2;

            var b3 = GC.GetAllocatedBytesForCurrentThread();
            var rNegZeroD = getNegZeroD();
            var coldAllocD = GC.GetAllocatedBytesForCurrentThread() - b3;

            coldAllocI.ShouldBe(0);
            coldAllocL.ShouldBe(0);
            coldAllocF.ShouldBe(0);
            coldAllocD.ShouldBe(0);

            // Warm loop allocation check
            loopSum(1).ShouldBe(0x13572468);
            var warmBefore = GC.GetAllocatedBytesForCurrentThread();
            var warmTotal = loopSum(500);
            var warmAfter = GC.GetAllocatedBytesForCurrentThread();
            (warmAfter - warmBefore).ShouldBe(0);
            warmTotal.ShouldBe(unchecked(0x13572468 * 500));

            // Bit-exact value checks
            getZero().ShouldBe(0);
            getMinusOne().ShouldBe(-1);
            rIntMin.ShouldBe(int.MinValue);
            getIntMax().ShouldBe(int.MaxValue);

            getLongMin().ShouldBe(long.MinValue);
            getLongMax().ShouldBe(long.MaxValue);
            rLongHex.ShouldBe(0x123456789ABCDEF0L);

            BitConverter.SingleToInt32Bits(rNegZeroF).ShouldBe(BitConverter.SingleToInt32Bits(-0.0f));
            float.IsNaN(getNaNF()).ShouldBeTrue();
            float.IsPositiveInfinity(getPosInfF()).ShouldBeTrue();
            BitConverter.SingleToInt32Bits(getPiF()).ShouldBe(BitConverter.SingleToInt32Bits(3.14159f));

            BitConverter.DoubleToInt64Bits(rNegZeroD).ShouldBe(BitConverter.DoubleToInt64Bits(-0.0d));
            double.IsNaN(getNaND()).ShouldBeTrue();
            double.IsNegativeInfinity(getNegInfD()).ShouldBeTrue();
            BitConverter.DoubleToInt64Bits(getPiD()).ShouldBe(BitConverter.DoubleToInt64Bits(Math.PI));
            return 0;
        });
    }

    [Fact]
    public async Task ConstantEncryption_StatelessXor_WithAntiTamperBridge_CorruptsConstantsOnVerifyBypassAndFailFastsOnTamper()
    {
        const string libSource = """
            public static class BridgeConstVault
            {
                public static string Compute()
                {
                    int a = 0x13572468;
                    long b = 0x123456789ABCDEF0L;
                    float f = 12.625f;
                    double d = 98.25;
                    return $"{a}|{b}|{f}|{d}";
                }
            }
            """;

        const string runnerSource = """
            using System;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("w9-bridge", isCollectible: true);
                    var asm = alc.LoadFromAssemblyPath(args[0]);
                    foreach (var t in asm.GetTypes())
                    {
                        var m = t.GetMethod("Compute");
                        if (m != null)
                        {
                            Console.WriteLine((string)m.Invoke(null, null)!);
                            return 0;
                        }
                    }
                    return 2;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "BridgeConstVault", libSource);
        var outputPath = Path.Combine(_dir, "BridgeConstVault.obf.dll");
        var bypassedPath = Path.Combine(_dir, "BridgeConstVault.bypassed.dll");
        var tamperedPath = Path.Combine(_dir, "BridgeConstVault.tampered.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "BridgeConstRunner", runnerSource);

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var expected = $"{0x13572468}|{0x123456789ABCDEF0L}|{12.625f}|{98.25}";

        var (okExit, okOut, okErr) = RunDotNetCapture(runnerPath, $"\"{outputPath}\"");
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain(expected);

        var obfBytes = await File.ReadAllBytesAsync(outputPath);

        // Patch <AntiTamper>.Verify() first instruction to `ret` (0x2A): _k stays masked -> wrong _r0.._r3 & _x -> wrong constants.
        var bypassedBytes = obfBytes.ToArray();
        using (var mod = ModuleDefMD.Load(bypassedBytes))
        {
            var verify = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>").FindMethod("Verify")!;
            var verifyIlStart = GetMethodIlStartFileOffset(bypassedBytes, verify);
            bypassedBytes[verifyIlStart] = 0x2A;
        }
        await File.WriteAllBytesAsync(bypassedPath, bypassedBytes);

        var (bypassExit, bypassOut, bypassErr) = RunDotNetCapture(runnerPath, $"\"{bypassedPath}\"");
        bypassExit.ShouldBe(0, bypassErr);
        bypassOut.ShouldNotContain(expected);

        // Tamper PE byte -> FailFast.
        var tamperedBytes = obfBytes.ToArray();
        var hashOff = AssemblyHashComputer.FindHashOffsetByMetadata(tamperedBytes);
        hashOff.ShouldBeGreaterThan(0);
        tamperedBytes[hashOff] ^= 0xFF;
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var (tamperExit, _, tamperErr) = RunDotNetCapture(runnerPath, $"\"{tamperedPath}\"");
        tamperExit.ShouldNotBe(0);
        tamperErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
    }

    [Fact]
    public async Task ConstantEncryption_StatelessXor_WithSymbolRenaming_DetectedByProtectedInputGuard()
    {
        const string source = """
            public static class GuardedStatelessTarget
            {
                public static int A() => 987654;
                public static long B() => 9876543210123L;
                public static float C() => 3.5f;
                public static double D() => 9.25;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "GuardedStateless", source);
        var outputPath = Path.Combine(_dir, "GuardedStateless.obf.dll");
        var secondPath = Path.Combine(_dir, "GuardedStateless.second.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.PreservePublicApi = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var first = await service.ObfuscateAsync(inputPath, outputPath, settings);
        first.Success.ShouldBeTrue(first.ErrorMessage);

        using (var obfMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            obfMod.Types.Any(t => string.Equals(t.Namespace?.String, "Obfy.Runtime", StringComparison.Ordinal))
                .ShouldBeFalse();
            ProtectedInputGuard.ContainsInjectedHelpers(obfMod).ShouldBeTrue();
        }

        var second = await service.ObfuscateAsync(outputPath, secondPath, settings);
        second.Success.ShouldBeFalse();
        second.ErrorMessage.ShouldNotBeNull().ShouldContain("already protected");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConstantEncryption_EnableMbaExpressions_SplitsInt32AndInt64ConstantsAccurately(bool alsoEncrypt)
    {
        const string source = """
            public static class Mba64Host
            {
                public static int IMin() => int.MinValue;
                public static int IMax() => int.MaxValue;
                public static int IMixed() => unchecked(0x12345678 + -987654);

                public static long LMin() => long.MinValue;
                public static long LMax() => long.MaxValue;
                public static long LHex() => 0x123456789ABCDEF0L;
                public static long LNeg() => -0x0FEDCBA987654321L;
                public static long LSum() => unchecked(424242424242L + 9876543210123L);
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"Mba64_{alsoEncrypt}", source);
        var outputPath = Path.Combine(_dir, $"Mba64_{alsoEncrypt}.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.ConstantEncryption.EncryptIntegers = alsoEncrypt;
        settings.ConstantEncryption.EncryptLongs = alsoEncrypt;
        settings.ConstantEncryption.EncryptFloats = false;
        settings.ConstantEncryption.EncryptDoubles = false;
        settings.ConstantEncryption.EnableMbaExpressions = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThanOrEqualTo(8);

        using (var obfMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            if (!alsoEncrypt)
                obfMod.Types.Any(t => t.Name == "<ConstantDecryptor>").ShouldBeFalse();

            var host = obfMod.Types.Single(t => t.Name == "Mba64Host");
            var longMethods = new[] { "LMin", "LMax", "LHex", "LNeg", "LSum" }
                .Select(n => host.FindMethod(n)!)
                .ToList();

            longMethods.Any(m => m.Body.Instructions.Any(i =>
                i.Operand is IMethod called && called.Name == "get_TickCount")).ShouldBeTrue();
            longMethods.Any(m =>
                m.Body.Instructions.Any(i => i.OpCode.Code == Code.Xor) &&
                m.Body.Instructions.Any(i => i.OpCode.Code == Code.And) &&
                m.Body.Instructions.Any(i => i.OpCode.Code == Code.Shl) &&
                m.Body.Instructions.Any(i => i.OpCode.Code == Code.Add)).ShouldBeTrue();
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("Mba64Host")!;
            ((int)t.GetMethod("IMin")!.Invoke(null, null)!).ShouldBe(int.MinValue);
            ((int)t.GetMethod("IMax")!.Invoke(null, null)!).ShouldBe(int.MaxValue);
            ((int)t.GetMethod("IMixed")!.Invoke(null, null)!).ShouldBe(unchecked(0x12345678 + -987654));

            ((long)t.GetMethod("LMin")!.Invoke(null, null)!).ShouldBe(long.MinValue);
            ((long)t.GetMethod("LMax")!.Invoke(null, null)!).ShouldBe(long.MaxValue);
            ((long)t.GetMethod("LHex")!.Invoke(null, null)!).ShouldBe(0x123456789ABCDEF0L);
            ((long)t.GetMethod("LNeg")!.Invoke(null, null)!).ShouldBe(-0x0FEDCBA987654321L);
            ((long)t.GetMethod("LSum")!.Invoke(null, null)!).ShouldBe(unchecked(424242424242L + 9876543210123L));
            return 0;
        });
    }

    [Fact]
    public async Task ConstantEncryption_ExplicitAes256_PreservesCachedDecryptorAndExecutesAccurately()
    {
        const string source = """
            using System;

            public static class AesConstTarget
            {
                public static int LoopInt(int count)
                {
                    int sum = 0;
                    for (int i = 0; i < count; i++)
                        sum = unchecked(sum + 0x24681357);
                    return sum;
                }
                public static int IMin() => int.MinValue;
                public static long LMin() => long.MinValue;
                public static float NegZeroF() => -0.0f;
                public static float NaNF() => float.NaN;
                public static double NegZeroD() => -0.0d;
                public static double InfD() => double.PositiveInfinity;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "AesConstTarget", source);
        var outputPath = Path.Combine(_dir, "AesConstTarget.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Aes256;
        settings.ConstantEncryption.IntegerThreshold = 2;
        settings.ConstantEncryption.LongThreshold = 2;
        settings.ConstantEncryption.SkipCommonFloats = true;
        settings.ConstantEncryption.SkipCommonDoubles = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var mod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            var decryptor = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<ConstantDecryptor>");
            decryptor.FindField("_d").ShouldNotBeNull();
            decryptor.FindField("_cm").ShouldNotBeNull();
            decryptor.FindField("_ci").ShouldNotBeNull();
            decryptor.FindField("_cl").ShouldNotBeNull();
            decryptor.FindField("_cf").ShouldNotBeNull();
            decryptor.FindField("_cd").ShouldNotBeNull();
            decryptor.FindMethod("D").ShouldNotBeNull();
            ProtectedInputGuard.ContainsInjectedHelpers(mod).ShouldBeTrue();
        }

        WithLoadedAssembly(outputPath, asm =>
        {
            var t = asm.GetType("AesConstTarget")!;
            var loop = t.GetMethod("LoopInt")!.CreateDelegate<Func<int, int>>();
            loop(1).ShouldBe(0x24681357);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var total = loop(200);
            var after = GC.GetAllocatedBytesForCurrentThread();
            (after - before).ShouldBe(0);
            total.ShouldBe(unchecked(0x24681357 * 200));

            ((int)t.GetMethod("IMin")!.Invoke(null, null)!).ShouldBe(int.MinValue);
            ((long)t.GetMethod("LMin")!.Invoke(null, null)!).ShouldBe(long.MinValue);
            BitConverter.SingleToInt32Bits((float)t.GetMethod("NegZeroF")!.Invoke(null, null)!)
                .ShouldBe(BitConverter.SingleToInt32Bits(-0.0f));
            float.IsNaN((float)t.GetMethod("NaNF")!.Invoke(null, null)!).ShouldBeTrue();
            BitConverter.DoubleToInt64Bits((double)t.GetMethod("NegZeroD")!.Invoke(null, null)!)
                .ShouldBe(BitConverter.DoubleToInt64Bits(-0.0d));
            double.IsPositiveInfinity((double)t.GetMethod("InfD")!.Invoke(null, null)!).ShouldBeTrue();
            return 0;
        });
    }

    #endregion
}
