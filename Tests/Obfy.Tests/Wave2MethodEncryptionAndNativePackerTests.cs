using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Runtime;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave2MethodEncryptionAndNativePackerTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave2e");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region OBF-027: Stream-Cipher MethodEncryption, Encrypted Table, Scrubbing & AntiTamper Bridge

    [Fact]
    public async Task MethodEncryption_V2Blob_EncryptsTable_NoPlaintextRvas_AndDistinctNoncesAcrossRuns()
    {
        const string source = """
            public static class Vault
            {
                public static int Alpha(int x)
                {
                    int acc = x * 3 + 7;
                    return acc ^ 0x55;
                }

                public static int Beta(int x)
                {
                    int acc = x * 11 - 5;
                    return acc + 19;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "V2TableLib", source);
        var out1 = Path.Combine(_dir, "V2TableLib.1.dll");
        var out2 = Path.Combine(_dir, "V2TableLib.2.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.MethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var res1 = await service.ObfuscateAsync(inputPath, out1, settings);
        res1.Success.ShouldBeTrue(res1.ErrorMessage);
        var res2 = await service.ObfuscateAsync(inputPath, out2, settings);
        res2.Success.ShouldBeTrue(res2.ErrorMessage);

        var pe1 = await File.ReadAllBytesAsync(out1);
        var pe2 = await File.ReadAllBytesAsync(out2);
        var coreBytes = await File.ReadAllBytesAsync(typeof(MethodEncryptionMetadata).Assembly.Location);

        var legacyMagic = MethodEncryptionMetadata.Magic;
        // Legacy fixed magic must NOT appear in either output or in Obfy.Core.dll.
        pe1.AsSpan().IndexOf(legacyMagic).ShouldBe(-1);
        pe2.AsSpan().IndexOf(legacyMagic).ShouldBe(-1);
        coreBytes.AsSpan().IndexOf(legacyMagic).ShouldBe(-1);

        int blobOff1;
        int blobOff2;
        byte[] magic1;
        byte[] magic2;
        using (var mod1 = ModuleDefMD.Load(pe1))
        {
            var blobField = mod1.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").FindField("_blob").ShouldNotBeNull();
            blobOff1 = (int)mod1.Metadata.PEImage.ToFileOffset(blobField.RVA);
            magic1 = pe1.AsSpan(blobOff1, MethodEncryptionMetadata.MagicLength).ToArray();
        }
        using (var mod2 = ModuleDefMD.Load(pe2))
        {
            var blobField = mod2.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").FindField("_blob").ShouldNotBeNull();
            blobOff2 = (int)mod2.Metadata.PEImage.ToFileOffset(blobField.RVA);
            magic2 = pe2.AsSpan(blobOff2, MethodEncryptionMetadata.MagicLength).ToArray();
        }

        magic1.ShouldNotBe(magic2, "per-build random blob magic must differ across builds");
        magic1.ShouldNotBe(legacyMagic.ToArray());

        var count = BinaryPrimitives.ReadInt32LittleEndian(pe1.AsSpan(blobOff1 + MethodEncryptionMetadata.CountOffset));
        var version = BinaryPrimitives.ReadInt32LittleEndian(pe1.AsSpan(blobOff1 + MethodEncryptionMetadata.FormatVersionOffset));
        count.ShouldBeGreaterThanOrEqualTo(2);
        version.ShouldBe(MethodEncryptionMetadata.FormatVersion);

        // Masked master keys must differ across runs (CSPRNG).
        var maskedKey1 = pe1.AsSpan(blobOff1 + MethodEncryptionMetadata.MasterKeyOffset, MethodEncryptionMetadata.MasterKeySize);
        var maskedKey2 = pe2.AsSpan(blobOff2 + MethodEncryptionMetadata.MasterKeyOffset, MethodEncryptionMetadata.MasterKeySize);
        maskedKey1.SequenceEqual(maskedKey2).ShouldBeFalse("CSPRNG master key must differ across builds");

        // The encrypted table bytes in PE must not contain plaintext method RVAs.
        var encryptedTable = pe1.AsSpan(
            blobOff1 + MethodEncryptionMetadata.V2HeaderSize,
            count * MethodEncryptionMetadata.V2EntrySize);
        using (var mod = ModuleDefMD.Load(pe1))
        {
            var vault = mod.Types.Single(t => t.Name == "Vault");
            Span<byte> rvaLe = stackalloc byte[4];
            foreach (var m in vault.Methods)
            {
                if (m.RVA == 0)
                    continue;
                BinaryPrimitives.WriteUInt32LittleEndian(rvaLe, (uint)m.RVA);
                encryptedTable.IndexOf(rvaLe).ShouldBe(-1, $"plaintext RVA for {m.Name} must not appear in encrypted table");
            }
        }
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task MethodEncryption_V2_ExecutesInChildProcess_AndScrubsBlobInMemoryAfterCctor()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Child encodes the magic bytes with a different XOR mask so this test assembly does not embed a second Magic copy.
        const string source = """
            using System;
            using System.Runtime.InteropServices;

            public static class Target
            {
                public static int Compute(int a, int b)
                {
                    int v = (a * 17) + (b ^ 0x13);
                    return v + 5;
                }
            }

            public static class Program
            {
                public static int Main(string[] args)
                {
                    int expectedCount = int.Parse(args[0]);
                    int result = Target.Compute(3, 10);

                    var hinst = Marshal.GetHINSTANCE(typeof(Program).Module);
                    if (hinst == IntPtr.Zero || hinst == new IntPtr(-1))
                        return 10;

                    int lfanew = Marshal.ReadInt32(hinst, 0x3C);
                    int numSections = Marshal.ReadInt16(hinst, lfanew + 6);
                    int sizeOfOptional = Marshal.ReadInt16(hinst, lfanew + 20);
                    int secTable = lfanew + 24 + sizeOfOptional;

                    byte[] magic = Convert.FromHexString(args[1]);

                    int found = -1;
                    for (int sec = 0; sec < numSections && found < 0; sec++)
                    {
                        int rec = secTable + sec * 40;
                        int vsize = Marshal.ReadInt32(hinst, rec + 8);
                        int va = Marshal.ReadInt32(hinst, rec + 12);
                        int rawSize = Marshal.ReadInt32(hinst, rec + 16);
                        int limit = Math.Min(vsize, rawSize);
                        if (va <= 0 || limit < 16)
                            continue;

                        for (int i = va; i <= va + limit - 16; i++)
                        {
                            bool match = true;
                            for (int j = 0; j < 16; j++)
                            {
                                if (Marshal.ReadByte(hinst, i + j) != magic[j])
                                {
                                    match = false;
                                    break;
                                }
                            }

                            if (match)
                            {
                                found = i;
                                break;
                            }
                        }
                    }

                    if (found < 0)
                        return 11;

                    int scrubLen = (56 - 16) + expectedCount * 20;
                    for (int s = 0; s < scrubLen; s++)
                    {
                        if (Marshal.ReadByte(hinst, found + 16 + s) != 0)
                        {
                            Console.WriteLine("UNSCRUBBED_AT=" + s);
                            return 12;
                        }
                    }

                    Console.WriteLine("RESULT=" + result);
                    Console.WriteLine("SCRUBBED=True");
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "scrub-in");
        var outDir = Path.Combine(_dir, "scrub-out");
        Directory.CreateDirectory(outDir);
        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "ScrubApp", source);
        var outputPath = Path.Combine(outDir, "ScrubApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.MethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        WriteRuntimeConfig(outputPath);

        var pe = await File.ReadAllBytesAsync(outputPath);
        pe.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);
        int blobAt;
        using (var mod = ModuleDefMD.Load(pe))
        {
            var blobField = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").FindField("_blob").ShouldNotBeNull();
            blobAt = (int)mod.Metadata.PEImage.ToFileOffset(blobField.RVA);
        }
        var magicHex = Convert.ToHexString(pe.AsSpan(blobAt, MethodEncryptionMetadata.MagicLength));
        var count = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(blobAt + MethodEncryptionMetadata.CountOffset));
        count.ShouldBeGreaterThanOrEqualTo(2);

        var (exit, stdout, stderr) = RunDotnet(outputPath, $"{count} {magicHex}");
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        var expectedValue = (3 * 17) + (10 ^ 0x13) + 5;
        stdout.ShouldContain($"RESULT={expectedValue}");
        stdout.ShouldContain("SCRUBBED=True");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WindowsOnly")]
    public async Task MethodEncryption_WithAntiTamperIntegrityBridge_PassesUntampered_AndFailsDecryptionWhenVerifyPatchedToRet(
        bool checkModuleInitializer)
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            public static class SecretCalc
            {
                public static int ComputeSecret(int x)
                {
                    int y = x * 100 + 291;
                    return y;
                }
            }

            public static class Program
            {
                public static int Main()
                {
                    int val = SecretCalc.ComputeSecret(40);
                    Console.WriteLine("SECRET=" + val);
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, $"bridge-in-{checkModuleInitializer}");
        var okDir = Path.Combine(_dir, $"bridge-ok-{checkModuleInitializer}");
        var patchedDir = Path.Combine(_dir, $"bridge-patched-{checkModuleInitializer}");
        Directory.CreateDirectory(okDir);
        Directory.CreateDirectory(patchedDir);

        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "BridgeMcApp", source);
        var outputPath = Path.Combine(okDir, "BridgeMcApp.exe");
        var patchedPath = Path.Combine(patchedDir, "BridgeMcApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = checkModuleInitializer;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        WriteRuntimeConfig(outputPath);

        var pe = await File.ReadAllBytesAsync(outputPath);
        int verifyStartOffset;
        using (var mod = ModuleDefMD.Load(pe))
        {
            var antiTamper = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
            var verify = antiTamper.FindMethod("Verify").ShouldNotBeNull();
            var unmask = antiTamper.FindMethod("UnmaskKey").ShouldNotBeNull();

            var crypt = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
            var decrypt = crypt.FindMethod("DecryptBodies").ShouldNotBeNull();
            decrypt.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is IMethod m &&
                m.Name == unmask.Name &&
                m.DeclaringType?.FullName == antiTamper.FullName).ShouldBeTrue();

            var rvaOffset = (int)mod.Metadata.PEImage.ToFileOffset(verify.RVA);
            var flags = pe[rvaOffset];
            var headerBytes = (flags & 0x03) == 0x03 ? ((pe[rvaOffset + 1] >> 4) * 4) : 1;
            verifyStartOffset = rvaOffset + headerBytes;
        }

        // Untampered runs cleanly and computes the secret.
        var (okExit, okOut, okErr) = RunDotnet(outputPath, string.Empty);
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain("SECRET=4291");

        // Patch Verify() first IL instruction to `ret` (0x2A).
        var patched = pe.ToArray();
        patched[verifyStartOffset] = 0x2A;
        await File.WriteAllBytesAsync(patchedPath, patched);
        WriteRuntimeConfig(patchedPath);

        var (patchedExit, patchedOut, _) = RunDotnet(patchedPath, string.Empty);
        patchedExit.ShouldNotBe(0);
        patchedOut.ShouldNotContain("SECRET=4291");
    }

    [Fact]
    public async Task MethodImageDecryptor_DecryptsV2BlobWithScrubbing_AndStillDecryptsLegacyV1Blob()
    {
        const string source = """
            public static class Lib
            {
                public static int Get()
                {
                    int x = 19;
                    int y = 23;
                    return x + y;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "V1V2Lib", source);
        var v2Path = Path.Combine(_dir, "V1V2Lib.v2.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.MethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        await processor.SaveAsync(context, v2Path);

        // 1. Randomized v2 blob decrypts cleanly, scrubs [magicAt + 16 .. magicAt + 56 + count * 20), and executes via LoadFromStream.
        var buildParams = context.MethodEncryptionParams.ShouldNotBeNull();
        var v2Bytes = await File.ReadAllBytesAsync(v2Path);
        v2Bytes.AsSpan().IndexOf(MethodImageDecryptor.Magic).ShouldBe(-1);
        var magicAt = v2Bytes.AsSpan().IndexOf(buildParams.Magic);
        magicAt.ShouldBeGreaterThanOrEqualTo(0);
        var count = BinaryPrimitives.ReadInt32LittleEndian(v2Bytes.AsSpan(magicAt + MethodImageDecryptor.CountOffset));
        count.ShouldBeGreaterThan(0);

        MethodImageDecryptor.Decrypt(
            v2Bytes,
            buildParams.GetMagicCopy(),
            buildParams.TableNonceLo,
            buildParams.TableNonceHi,
            buildParams.GetKeyMaskCopy());
        v2Bytes.AsSpan(
            magicAt + MethodImageDecryptor.MagicLength,
            (MethodImageDecryptor.V2HeaderSize - MethodImageDecryptor.MagicLength) + count * MethodImageDecryptor.V2EntrySize)
            .ToArray().ShouldAllBe(b => b == 0);
        InvokeStaticInt(v2Bytes, "Lib", "Get").ShouldBe(42);

        // 2. Legacy v1 blob (formatVersion == 0, 16-byte entry, 1-byte XOR) still decrypts cleanly.
        var origBytes = await File.ReadAllBytesAsync(inputPath);
        uint methodRva;
        using (var origMod = ModuleDefMD.Load(origBytes))
        {
            methodRva = (uint)origMod.Types.Single(t => t.Name == "Lib").Methods.Single(m => m.Name == "Get").RVA;
        }

        // Read IL layout for Lib.Get and XOR its IL bytes with legacy 1-byte key 0x5A.
        var v1BlobSize = MethodImageDecryptor.MagicLength + MethodImageDecryptor.HeaderBytes + MethodImageDecryptor.EntryBytes;
        var v1Pe = new byte[origBytes.Length + v1BlobSize];
        Buffer.BlockCopy(origBytes, 0, v1Pe, 0, origBytes.Length);

        int fileOff;
        using (var origMod = ModuleDefMD.Load(origBytes))
        {
            var rva = origMod.Types.Single(t => t.Name == "Lib").Methods.Single(m => m.Name == "Get").RVA;
            fileOff = (int)origMod.Metadata.PEImage.ToFileOffset(rva);
        }

        var firstByte = v1Pe[fileOff];
        int headerSize;
        int ilSize;
        if ((firstByte & 3) == 2)
        {
            headerSize = 1;
            ilSize = firstByte >> 2;
        }
        else
        {
            headerSize = ((v1Pe[fileOff + 1] >> 4) & 0xF) * 4;
            ilSize = BinaryPrimitives.ReadInt32LittleEndian(v1Pe.AsSpan(fileOff + 4));
        }

        const byte legacyKey = 0x5A;
        for (var b = 0; b < ilSize; b++)
            v1Pe[fileOff + headerSize + b] ^= legacyKey;

        var blobAt = origBytes.Length;
        MethodImageDecryptor.Magic.CopyTo(v1Pe.AsSpan(blobAt));
        BinaryPrimitives.WriteInt32LittleEndian(v1Pe.AsSpan(blobAt + MethodImageDecryptor.MagicLength), 1);
        BinaryPrimitives.WriteInt32LittleEndian(v1Pe.AsSpan(blobAt + MethodImageDecryptor.MagicLength + 4), 0); // v1 formatVersion = 0
        var entryOff = blobAt + MethodImageDecryptor.MagicLength + MethodImageDecryptor.HeaderBytes;
        BinaryPrimitives.WriteUInt32LittleEndian(v1Pe.AsSpan(entryOff), methodRva);
        BinaryPrimitives.WriteInt32LittleEndian(v1Pe.AsSpan(entryOff + 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(v1Pe.AsSpan(entryOff + 8), ilSize);
        BinaryPrimitives.WriteInt32LittleEndian(v1Pe.AsSpan(entryOff + MethodImageDecryptor.KeyOffset), legacyKey);

        MethodImageDecryptor.Decrypt(v1Pe);
        BinaryPrimitives.ReadInt32LittleEndian(v1Pe.AsSpan(blobAt + MethodImageDecryptor.MagicLength)).ShouldBe(0);
        InvokeStaticInt(v1Pe, "Lib", "Get").ShouldBe(42);
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task MethodEncryption_CombinedWithAntiTamperControlFlowAndRenaming_ExecutesInChildProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            internal static class Logic
            {
                internal static int Accumulate(int n)
                {
                    int total = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if ((i & 1) == 0)
                            total += i * 3 + 1;
                        else
                            total ^= i + 7;
                    }
                    return total;
                }

                internal static string FormatAnswer(int value)
                {
                    return "COMBINED=" + value;
                }
            }

            public static class Program
            {
                public static int Main()
                {
                    int val = Logic.Accumulate(12);
                    Console.WriteLine(Logic.FormatAnswer(val));
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "combined-in");
        var outDir = Path.Combine(_dir, "combined-out");
        Directory.CreateDirectory(outDir);
        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "CombinedMcApp", source);
        var outputPath = Path.Combine(outDir, "CombinedMcApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Combined;
        settings.ControlFlow.Intensity = 100;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsEncrypted.ShouldBeGreaterThanOrEqualTo(3);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBeGreaterThan(0);
        result.Statistics.TypesRenamed.ShouldBeGreaterThan(0);
        result.Statistics.MethodsRenamed.ShouldBeGreaterThan(0);
        WriteRuntimeConfig(outputPath);

        var pe = await File.ReadAllBytesAsync(outputPath);
        pe.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);

        using (var mod = ModuleDefMD.Load(pe))
        {
            mod.Types.Any(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").ShouldBeFalse();
            mod.Types.Any(t => t.FullName == "Obfy.Runtime.<AntiTamper>").ShouldBeFalse();
            mod.Types.Any(t => t.Name == "Logic").ShouldBeFalse();
            mod.GetTypes()
                .SelectMany(t => t.Fields)
                .Any(f => f.HasFieldRVA &&
                          f.InitialValue is { Length: >= MethodEncryptionMetadata.V2HeaderSize + MethodEncryptionMetadata.V2EntrySize } init &&
                          BinaryPrimitives.ReadInt32LittleEndian(init.AsSpan(MethodEncryptionMetadata.FormatVersionOffset)) == MethodEncryptionMetadata.FormatVersion)
                .ShouldBeTrue();
        }

        int expected = 0;
        for (int i = 0; i < 12; i++)
        {
            if ((i & 1) == 0)
                expected += i * 3 + 1;
            else
                expected ^= i + 7;
        }

        var (exit, stdout, stderr) = RunDotnet(outputPath, string.Empty);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain($"COMBINED={expected}");
    }

    #endregion

    #region OBF-029: NativeHost v3 Hardening, RuntimeConfig Auth, Host Section Binding & Env Stripping

    [Fact]
    public async Task NativePacker_V3Header_AntiDebugFlag_StripsHostileEnvVars_AndExecutesCleanly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("HOOKS=" + (Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS") ?? "<null>"));
                    Console.WriteLine("DEPS=" + (Environment.GetEnvironmentVariable("DOTNET_ADDITIONAL_DEPS") ?? "<null>"));
                    Console.WriteLine("PROF1=" + (Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") ?? "<null>"));
                    Console.WriteLine("PROF2=" + (Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") ?? "<null>"));
                    Console.WriteLine("PROFILER1=" + (Environment.GetEnvironmentVariable("CORECLR_PROFILER") ?? "<null>"));
                    Console.WriteLine("PROFILER_PATH1=" + (Environment.GetEnvironmentVariable("CORECLR_PROFILER_PATH") ?? "<null>"));
                    Console.WriteLine("PROFILER2=" + (Environment.GetEnvironmentVariable("COR_PROFILER") ?? "<null>"));
                    Console.WriteLine("PROFILER_PATH2=" + (Environment.GetEnvironmentVariable("COR_PROFILER_PATH") ?? "<null>"));
                    Console.WriteLine("PORTS1=" + (Environment.GetEnvironmentVariable("DOTNET_DiagnosticPorts") ?? "<null>"));
                    Console.WriteLine("PORTS2=" + (Environment.GetEnvironmentVariable("COMPlus_DiagnosticPorts") ?? "<null>"));
                    Console.WriteLine("DIAG1=" + (Environment.GetEnvironmentVariable("DOTNET_EnableDiagnostics") ?? "<null>"));
                    Console.WriteLine("DIAG2=" + (Environment.GetEnvironmentVariable("COMPlus_EnableDiagnostics") ?? "<null>"));
                    return 33;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, "V3PackedApp", source);
        var outputPath = Path.Combine(_dir, "V3PackedApp.obf.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.AntiDebug = true;
        settings.Packing.Enabled = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var packed = await File.ReadAllBytesAsync(outputPath);
        var overlayAt = packed.AsSpan().IndexOf(NativePacker.Magic);
        overlayAt.ShouldBeGreaterThanOrEqualTo(0);

        var header = packed.AsSpan(overlayAt, NativePacker.OverlayHeader.Size);
        NativePacker.OverlayHeader.Size.ShouldBe(148);
        NativePacker.OverlayHeader.AadSize.ShouldBe(132);
        NativePacker.OverlayHeader.TagOffset.ShouldBe(132);

        BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.VersionOffset..]).ShouldBe(3u);
        BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.HeaderSizeOffset..]).ShouldBe(148u);
        BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.FlagsOffset..]).ShouldBe(
            NativePacker.OverlayHeader.FlagAesGcm |
            NativePacker.OverlayHeader.FlagVerifyRuntimeConfig |
            NativePacker.OverlayHeader.FlagAntiDebug);

        var (exit, stdout, stderr) = RunNative(outputPath, new Dictionary<string, string?>
        {
            ["DOTNET_STARTUP_HOOKS"] = "malicious-hook.dll",
            ["DOTNET_ADDITIONAL_DEPS"] = "malicious-deps.json",
            ["CORECLR_ENABLE_PROFILING"] = "1",
            ["COR_ENABLE_PROFILING"] = "1",
            ["CORECLR_PROFILER"] = "{11111111-1111-1111-1111-111111111111}",
            ["CORECLR_PROFILER_PATH"] = "malicious-profiler.dll",
            ["COR_PROFILER"] = "{22222222-2222-2222-2222-222222222222}",
            ["COR_PROFILER_PATH"] = "malicious-cor-profiler.dll",
            ["DOTNET_DiagnosticPorts"] = "malicious-port",
            ["COMPlus_DiagnosticPorts"] = "malicious-complus-port",
            ["DOTNET_EnableDiagnostics"] = "1",
            ["COMPlus_EnableDiagnostics"] = "1"
        });

        exit.ShouldBe(33, stderr);
        stdout.ShouldContain("HOOKS=<null>");
        stdout.ShouldContain("DEPS=<null>");
        stdout.ShouldContain("PROF1=<null>");
        stdout.ShouldContain("PROF2=<null>");
        stdout.ShouldContain("PROFILER1=<null>");
        stdout.ShouldContain("PROFILER_PATH1=<null>");
        stdout.ShouldContain("PROFILER2=<null>");
        stdout.ShouldContain("PROFILER_PATH2=<null>");
        stdout.ShouldContain("PORTS1=<null>");
        stdout.ShouldContain("PORTS2=<null>");
        stdout.ShouldContain("DIAG1=0");
        stdout.ShouldContain("DIAG2=0");
    }

    [Fact]
    public void NativePacker_TamperedOrMissingRuntimeConfig_FailsLaunchBeforeHostfxr()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("PAYLOAD_RAN");
                    return 0;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, "CfgAuthApp", source);
        var outputPath = Path.Combine(_dir, "CfgAuthApp.packed.exe");
        File.Copy(inputPath, outputPath);
        NativePacker.Pack(outputPath, new ObfySettings { Packing = { Enabled = true } }, inputPath);

        var cfgPath = NativePacker.RuntimeConfigPathFor(outputPath);
        File.Exists(cfgPath).ShouldBeTrue();
        var originalCfg = File.ReadAllBytes(cfgPath);

        // 1. Tamper 1 byte in .runtimeconfig.json -> must fail before payload runs.
        var tamperedCfg = originalCfg.ToArray();
        tamperedCfg[^1] ^= 0x20; // flip bit in trailing '}' or whitespace
        File.WriteAllBytes(cfgPath, tamperedCfg);

        var (tamperExit, tamperOut, tamperErr) = RunNative(outputPath);
        tamperExit.ShouldBe(1);
        tamperOut.ShouldNotContain("PAYLOAD_RAN");
        tamperErr.ShouldContain("runtimeconfig.json");

        // 2. Delete .runtimeconfig.json -> must fail before payload runs.
        File.Delete(cfgPath);
        var (missingExit, missingOut, missingErr) = RunNative(outputPath);
        missingExit.ShouldBe(1);
        missingOut.ShouldNotContain("PAYLOAD_RAN");
        missingErr.ShouldContain("runtimeconfig.json");

        // 3. Restoring exact original .runtimeconfig.json succeeds.
        File.WriteAllBytes(cfgPath, originalCfg);
        var (okExit, okOut, okErr) = RunNative(outputPath);
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain("PAYLOAD_RAN");
    }

    [Theory]
    [InlineData(".text\0\0\0")]
    [InlineData(".rsrc\0\0\0")]
    public void NativePacker_TamperedHostSection_FailsAesGcmDecryption(string sectionName)
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("PAYLOAD_RAN");
                    return 0;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, $"TamperHost_{sectionName.TrimEnd('\0')}", source);
        var outputPath = Path.Combine(_dir, $"TamperHost_{sectionName.TrimEnd('\0')}.packed.exe");
        File.Copy(inputPath, outputPath);
        NativePacker.Pack(outputPath, new ObfySettings { Packing = { Enabled = true } }, inputPath);

        var packed = File.ReadAllBytes(outputPath);
        int rawPtr;
        int rawSize;
        int virtSize;
        using (var pe = new PEReader(new MemoryStream(packed, writable: false)))
        {
            var sec = pe.PEHeaders.SectionHeaders.Single(s => s.Name == sectionName.TrimEnd('\0'));
            rawPtr = sec.PointerToRawData;
            rawSize = sec.SizeOfRawData;
            virtSize = sec.VirtualSize;
        }

        // Flip 1 bit in the trailing alignment padding of the section so native host execution reaches
        // compute_host_binding_hash and fails AES-GCM authentication with exit 1.
        rawSize.ShouldBeGreaterThan(virtSize);
        packed[rawPtr + rawSize - 1] ^= 0x01;
        File.WriteAllBytes(outputPath, packed);

        var (exit, stdout, stderr) = RunNative(outputPath);
        exit.ShouldBe(1);
        stdout.ShouldNotContain("PAYLOAD_RAN");
        stderr.ShouldContain("invalid payload");
    }

    [Fact]
    public void NativePacker_TamperedBootstrapResourceBytes_FailsAesGcmDecryption()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("PAYLOAD_RAN");
                    return 0;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, "TamperBootstrapApp", source);
        var outputPath = Path.Combine(_dir, "TamperBootstrapApp.packed.exe");
        File.Copy(inputPath, outputPath);
        NativePacker.Pack(outputPath, new ObfySettings { Packing = { Enabled = true } }, inputPath);

        var packed = File.ReadAllBytes(outputPath);
        // Locate the embedded BOOTSTRAP RCDATA resource inside .rsrc and tamper 1 byte of it.
        TryLocateBootstrapRcDataResource(packed, out var bootstrapOffset, out var bootstrapSize).ShouldBeTrue();
        bootstrapSize.ShouldBeGreaterThan(28);
        packed[bootstrapOffset + 28] ^= 0x01;
        File.WriteAllBytes(outputPath, packed);

        var (exit, stdout, stderr) = RunNative(outputPath);
        exit.ShouldBe(1);
        stdout.ShouldNotContain("PAYLOAD_RAN");
        stderr.ShouldContain("invalid payload");
    }

    [Fact]
    public void NativeHost_Binary_HasNoPlaintextStackStrings_AndUsesFileShareReadOnly()
    {
        using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(NativePacker.EmbeddedName);
        stream.ShouldNotBeNull();
        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        var exe = ms.ToArray();

        // Neither UTF-16LE string constructed on stack in host.c may appear verbatim in the host binary.
        exe.AsSpan().IndexOf(Encoding.Unicode.GetBytes("ObfyPackedRun")).ShouldBe(-1);
        exe.AsSpan().IndexOf(Encoding.Unicode.GetBytes("Obfy.Runtime.PackedBootstrap, Obfy.PackedBootstrap")).ShouldBe(-1);

        // Non-.rsrc sections (.text, .rdata, .data, .pdata, .reloc) must also not contain "PackedBootstrap" or "ObfyPackedRun".
        using (var pe = new PEReader(new MemoryStream(exe, writable: false)))
        {
            foreach (var sec in pe.PEHeaders.SectionHeaders)
            {
                if (sec.Name == ".rsrc" || sec.SizeOfRawData == 0)
                    continue;
                var slice = exe.AsSpan(sec.PointerToRawData, sec.SizeOfRawData);
                slice.IndexOf(Encoding.Unicode.GetBytes("PackedBootstrap")).ShouldBe(-1, $"UTF-16 PackedBootstrap in {sec.Name}");
                slice.IndexOf(Encoding.ASCII.GetBytes("PackedBootstrap")).ShouldBe(-1, $"ASCII PackedBootstrap in {sec.Name}");
                slice.IndexOf(Encoding.ASCII.GetBytes("ObfyPackedRun")).ShouldBe(-1, $"ASCII ObfyPackedRun in {sec.Name}");
            }
        }

        var repoRoot = FindRepoRoot();
        var hostC = File.ReadAllText(Path.Combine(repoRoot, "Src", "Obfy.NativeHost", "host.c"));
        hostC.ShouldNotContain("FILE_SHARE_WRITE");
        hostC.ShouldContain("FILE_SHARE_READ");
    }

    [Fact]
    public void NativePacker_ValidationGuards_RejectInvalidSectionCountAndBindingHashLength()
    {
        var pe = new byte[512];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3C), 0x80u);
        pe[0x80] = (byte)'P';
        pe[0x81] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x80 + 6), 97); // > 96
        Should.Throw<InvalidOperationException>(() => NativePacker.ComputeHostBindingHash(pe));

        var header = NativePacker.BuildHeader(
            payloadLength: 16,
            nonce: new byte[NativePacker.OverlayHeader.NonceSize],
            shareA: new byte[NativePacker.OverlayHeader.KeySize],
            shareB: new byte[NativePacker.OverlayHeader.KeySize],
            tfmMajor: NativePacker.MinPayloadMajor);
        Should.Throw<ArgumentException>(() => NativePacker.ReconstructKey(header, new byte[16]));
    }

    [Fact]
    public void MethodEncryptionPePostProcessor_ClearsMasterKeyOnFailure()
    {
        var method = new MethodDefUser("Dummy", MethodSig.CreateStatic(new ModuleDefUser("m").CorLibTypes.Void));
        var masterKey = RandomNumberGenerator.GetBytes(MethodEncryptionMetadata.MasterKeySize);
        var metadata = new MethodEncryptionMetadata([new EncryptedMethodBody(method, 1u, 2u)], masterKey);
        var ctx = PipelineContext.ForAssembly(new ModuleDefUser("m"), new ObfySettings());
        ctx.MethodEncryptionMetadata = metadata;

        var processor = new MethodEncryptionPePostProcessor();
        Should.Throw<IOException>(() => processor.Process(Path.Combine(_dir, "missing.dll"), ctx));
        metadata.MasterKey.ShouldNotBeNull();
        metadata.MasterKey!.ShouldAllBe(b => b == 0);
    }

    #endregion

    #region Helpers

    private static int InvokeStaticInt(byte[] pe, string typeName, string methodName)
    {
        var alc = new AssemblyLoadContext($"wave2e-inv-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(new MemoryStream(pe));
            var method = asm.GetType(typeName)!.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;
            return (int)method.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunDotnet(string exePath, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{exePath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        return RunProcess(psi, "Child process timed out.");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunNative(
        string exePath,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (env is not null)
        {
            foreach (var (k, v) in env)
                psi.Environment[k] = v;
        }

        return RunProcess(psi, "Packed native host timed out.");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(
        ProcessStartInfo psi,
        string timeoutMessage)
    {
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue(timeoutMessage);
        return (proc.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    private static void WriteRuntimeConfig(string exePath)
    {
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
        File.WriteAllText(Path.ChangeExtension(exePath, ".runtimeconfig.json"), json);
    }

    private static bool TryLocateBootstrapRcDataResource(byte[] peBytes, out int dataFileOffset, out int dataSize)
    {
        dataFileOffset = 0;
        dataSize = 0;
        using var pe = new PEReader(new MemoryStream(peBytes, writable: false));
        var rsrcDir = pe.PEHeaders.PEHeader?.ResourceTableDirectory ?? default;
        if (rsrcDir.RelativeVirtualAddress <= 0 || rsrcDir.Size <= 0)
            return false;

        var rsrcBase = RvaToFileOffset(pe.PEHeaders.SectionHeaders, rsrcDir.RelativeVirtualAddress);
        if (rsrcBase < 0 || rsrcBase + 16 > peBytes.Length)
            return false;

        var rootNamed = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(rsrcBase + 12));
        var rootIds = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(rsrcBase + 14));
        for (var i = 0; i < rootNamed + rootIds; i++)
        {
            var entry = rsrcBase + 16 + i * 8;
            if (entry + 8 > peBytes.Length)
                return false;
            var typeId = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(entry));
            var typeOff = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(entry + 4));
            if (typeId != 10u || (typeOff & 0x80000000u) == 0u)
                continue;

            var nameDir = rsrcBase + (int)(typeOff & 0x7FFFFFFFu);
            if (nameDir + 16 > peBytes.Length)
                return false;
            var nameNamed = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(nameDir + 12));
            var nameIds = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(nameDir + 14));
            for (var j = 0; j < nameNamed + nameIds; j++)
            {
                var nEntry = nameDir + 16 + j * 8;
                if (nEntry + 8 > peBytes.Length)
                    return false;
                var nameOrId = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(nEntry));
                var langOff = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(nEntry + 4));
                if ((nameOrId & 0x80000000u) == 0u || (langOff & 0x80000000u) == 0u)
                    continue;

                var strPos = rsrcBase + (int)(nameOrId & 0x7FFFFFFFu);
                if (strPos + 2 > peBytes.Length)
                    return false;
                var charCount = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(strPos));
                var byteCount = charCount * 2;
                if (strPos + 2 + byteCount > peBytes.Length)
                    return false;
                if (!string.Equals(Encoding.Unicode.GetString(peBytes, strPos + 2, byteCount), "BOOTSTRAP", StringComparison.Ordinal))
                    continue;

                var langDir = rsrcBase + (int)(langOff & 0x7FFFFFFFu);
                if (langDir + 16 + 8 > peBytes.Length)
                    return false;
                var dataEntryRel = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(langDir + 16 + 4));
                if ((dataEntryRel & 0x80000000u) != 0u)
                    return false;

                var dataEntryOff = rsrcBase + (int)dataEntryRel;
                if (dataEntryOff + 16 > peBytes.Length)
                    return false;
                var dataRva = (int)BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(dataEntryOff));
                dataSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(dataEntryOff + 4));
                dataFileOffset = RvaToFileOffset(pe.PEHeaders.SectionHeaders, dataRva);
                return dataFileOffset >= 0 && dataSize > 0 && dataFileOffset + dataSize <= peBytes.Length;
            }
        }

        return false;
    }

    private static int RvaToFileOffset(System.Collections.Immutable.ImmutableArray<SectionHeader> sections, int rva)
    {
        foreach (var s in sections)
        {
            if (rva >= s.VirtualAddress && rva - s.VirtualAddress < s.SizeOfRawData)
                return s.PointerToRawData + (rva - s.VirtualAddress);
        }

        return -1;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root (Obfy.sln) not found.");
    }

    #endregion
}
