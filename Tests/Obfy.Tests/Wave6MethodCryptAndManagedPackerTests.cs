using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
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
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public sealed class Wave6MethodCryptAndManagedPackerTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave6a");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region Settings, Schema & ObfyConfigLoader Sync

    [Fact]
    public void Settings_LazyMethodEncryption_DefaultsFalse_Clones_AndResetsOnlyOnNonCustomPresets()
    {
        var settings = new ObfySettings();
        settings.Protection.LazyMethodEncryption.ShouldBeFalse();

        settings.Level = ObfuscationLevel.Custom;
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;

        var cloned = settings.Clone();
        cloned.Protection.LazyMethodEncryption.ShouldBeTrue();
        cloned.Protection.LazyMethodEncryption = false;
        settings.Protection.LazyMethodEncryption.ShouldBeTrue();

        var customApplied = settings.Clone();
        customApplied.Level = ObfuscationLevel.Custom;
        customApplied.ApplyLevel();
        customApplied.Protection.LazyMethodEncryption.ShouldBeTrue();

        foreach (var preset in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var applied = settings.Clone();
            applied.Level = preset;
            applied.ApplyLevel();
            applied.Protection.LazyMethodEncryption.ShouldBeFalse(
                $"Applying preset {preset} must reset LazyMethodEncryption back to false.");
        }
    }

    [Theory]
    [InlineData("minimal")]
    [InlineData("standard")]
    [InlineData("aggressive")]
    public void ObfyConfigLoader_LazyMethodEncryption_LoadsWithoutUnknownKeys_AndMarksDiffersFromPreset(string level)
    {
        var withBothJson = $$"""
            {
              "level": "{{level}}",
              "protection": {
                "methodEncryption": true,
                "lazyMethodEncryption": true
              }
            }
            """;
        var withBoth = ObfyConfigLoader.LoadFromJson(withBothJson);
        withBoth.UnknownKeys.ShouldBeEmpty();
        withBoth.Settings.Protection.MethodEncryption.ShouldBeTrue();
        withBoth.Settings.Protection.LazyMethodEncryption.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(withBoth.Settings).ShouldBeTrue();

        var lazyOnlyJson = $$"""
            {
              "level": "{{level}}",
              "protection": {
                "lazyMethodEncryption": true
              }
            }
            """;
        var lazyOnly = ObfyConfigLoader.LoadFromJson(lazyOnlyJson);
        lazyOnly.UnknownKeys.ShouldBeEmpty();
        lazyOnly.Settings.Protection.LazyMethodEncryption.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(lazyOnly.Settings).ShouldBeTrue();
    }

    [Fact]
    public void Schema_DefinesLazyMethodEncryptionBoolean_UnderStrictAdditionalPropertiesFalse()
    {
        var schemaPath = Path.Combine(FindRepoRoot(), "schemas", "obfy.schema.json");
        using var schemaDoc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var protectionSchema = schemaDoc.RootElement
            .GetProperty("properties")
            .GetProperty("protection");

        protectionSchema.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
        var lazyProp = protectionSchema.GetProperty("properties").GetProperty("lazyMethodEncryption");
        lazyProp.GetProperty("type").GetString().ShouldBe("boolean");
        lazyProp.GetProperty("default").GetBoolean().ShouldBeFalse();
    }

    #endregion

    #region OBF-027: Lazy Per-Type MethodEncryption

    [Fact]
    public async Task LazyMethodEncryption_MetadataAndIl_OmitsBulkDecryptBodies_EmitsPerTypeCctors_AndPreservesV2Blob()
    {
        const string source = """
            public static class AlphaType
            {
                public static int A1(int x) { int r = x * 5 + 3; return r ^ 0x11; }
                public static int A2(int x) { int r = x * 7 - 2; return r + 19; }
            }

            public static class BetaType
            {
                public static int B1(int x) { int r = x * 11 + 1; return r ^ 0x22; }
                public static int B2(int x) { int r = x * 13 - 4; return r + 29; }
            }

            public static class Program
            {
                public static int Main()
                {
                    int x = AlphaType.A1(3) + BetaType.B1(4);
                    return x;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, "LazyMetaApp", source);
        var outputPath = Path.Combine(_dir, "LazyMetaApp.obf.exe");

        // 1. Direct pass check on MethodEncryptionObfuscator metadata & groups.
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var context = PipelineContext.ForAssembly(mod, settings);
            var obfuscator = new MethodEncryptionObfuscator(NullLogger<MethodEncryptionObfuscator>.Instance);
            var unitResult = await obfuscator.ObfuscateAsync(context);
            unitResult.Success.ShouldBeTrue(unitResult.ErrorMessage);

            var metadata = context.MethodEncryptionMetadata.ShouldNotBeNull();
            metadata.Groups.Count.ShouldBeGreaterThanOrEqualTo(3);

            var expectedStart = 0;
            for (var g = 0; g < metadata.Groups.Count; g++)
            {
                var group = metadata.Groups[g];
                group.GroupId.ShouldBe(g);
                group.StartIndex.ShouldBe(expectedStart);
                group.Count.ShouldBeGreaterThan(0);

                var declType = metadata.Entries[group.StartIndex].Method.DeclaringType;
                for (var k = 0; k < group.Count; k++)
                    metadata.Entries[group.StartIndex + k].Method.DeclaringType.ShouldBe(declType);

                expectedStart += group.Count;
            }

            expectedStart.ShouldBe(metadata.Entries.Count);
        }

        // 2. Full service run checking emitted PE metadata, <MethodCrypt>, .cctors, and BeforeFieldInit.
        using var container = CoreServicesTestSupport.BuildContainer();
        var serviceResult = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        serviceResult.Success.ShouldBeTrue(serviceResult.ErrorMessage);

        var pe = await File.ReadAllBytesAsync(outputPath);
        pe.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);

        using var outMod = ModuleDefMD.Load(pe);
        var crypt = outMod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
        var blobField = crypt.FindField("_blob").ShouldNotBeNull();
        var blobAt = (int)outMod.Metadata.PEImage.ToFileOffset(blobField.RVA);
        var count = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(blobAt + MethodEncryptionMetadata.CountOffset));
        var version = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(blobAt + MethodEncryptionMetadata.FormatVersionOffset));
        count.ShouldBeGreaterThanOrEqualTo(5);
        version.ShouldBe(MethodEncryptionMetadata.FormatVersion);
        crypt.FindMethod("DecryptBodies").ShouldBeNull();
        var decryptGroup = crypt.FindMethod("DecryptGroup").ShouldNotBeNull();
        decryptGroup.MethodSig.Params.Count.ShouldBe(3);
        crypt.FindStaticConstructor().ShouldNotBeNull();
        crypt.Fields.Any(f => f.Name == "_lock").ShouldBeTrue();
        crypt.Fields.Any(f => f.Name == "_done").ShouldBeTrue();
        crypt.Fields.Any(f => f.Name == "_key").ShouldBeTrue();
        crypt.Fields.Any(f => f.Name == "_remainingGroups").ShouldBeTrue();
        crypt.Fields.Any(f => f.Name == "_blob").ShouldBeTrue();

        var moduleCctor = outMod.GlobalType.FindStaticConstructor().ShouldNotBeNull();
        var moduleCctorCalls = moduleCctor.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Call && i.Operand is IMethod)
            .Select(i => (IMethod)i.Operand)
            .ToList();
        moduleCctorCalls.ShouldNotContain(m => m.Name == "DecryptBodies");
        // Entry point class (Program) is decrypted once at startup; AlphaType/BetaType are NOT decrypted eagerly.
        moduleCctorCalls.Count(m => m.DeclaringType?.FullName == crypt.FullName && m.Name == decryptGroup.Name).ShouldBe(1);

        foreach (var typeName in new[] { "AlphaType", "BetaType" })
        {
            var type = outMod.Types.Single(t => t.Name == typeName);
            (type.Attributes & TypeAttributes.BeforeFieldInit).ShouldBe((TypeAttributes)0);

            var cctor = type.FindStaticConstructor().ShouldNotBeNull();
            cctor.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is IMethod m &&
                m.DeclaringType?.FullName == crypt.FullName &&
                m.Name == decryptGroup.Name).ShouldBeTrue();

            foreach (var method in type.Methods.Where(m => !m.IsStaticConstructor))
                (method.ImplAttributes & MethodImplAttributes.NoInlining).ShouldBe(MethodImplAttributes.NoInlining);
        }
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task LazyMethodEncryption_LiveChildProcess_LeavesUnusedTypeEncryptedUntilInvoked_ThenDecryptsAndScrubs()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            using System.Runtime.InteropServices;

            public static class UsedType
            {
                public static int Compute(int x)
                {
                    int a = x * 13 + 41;
                    for (int i = 0; i < 4; i++)
                        a ^= (i + 5);
                    return a;
                }
            }

            public static class UnusedType
            {
                public static int Compute(int x)
                {
                    int b = x * 29 - 17;
                    for (int i = 0; i < 4; i++)
                        b += (i * 3);
                    return b;
                }
            }

            public static class Program
            {
                public static int Main(string[] args)
                {
                    int usedVal = UsedType.Compute(7);
                    Console.WriteLine("USED_VAL=" + usedVal);

                    IntPtr baseAddr = Marshal.GetHINSTANCE(typeof(Program).Module);
                    if (baseAddr == IntPtr.Zero || baseAddr == new IntPtr(-1))
                        return 2;

                    int unusedIlRva = int.Parse(args[0]);
                    int unusedIlSize = int.Parse(args[1]);
                    byte[] liveUnusedBefore = new byte[unusedIlSize];
                    Marshal.Copy(IntPtr.Add(baseAddr, unusedIlRva), liveUnusedBefore, 0, unusedIlSize);
                    Console.WriteLine("UNUSED_IL_BEFORE=" + Convert.ToHexString(liveUnusedBefore));

                    int usedIlRva = int.Parse(args[2]);
                    int usedIlSize = int.Parse(args[3]);
                    byte[] liveUsed = new byte[usedIlSize];
                    Marshal.Copy(IntPtr.Add(baseAddr, usedIlRva), liveUsed, 0, usedIlSize);
                    Console.WriteLine("USED_IL=" + Convert.ToHexString(liveUsed));

                    int blobRva = int.Parse(args[4]);
                    int unusedTableStartByte = int.Parse(args[5]);
                    int unusedTableByteLen = int.Parse(args[6]);
                    byte[] liveUnusedTableBefore = new byte[unusedTableByteLen];
                    Marshal.Copy(IntPtr.Add(baseAddr, blobRva + 56 + unusedTableStartByte), liveUnusedTableBefore, 0, unusedTableByteLen);
                    Console.WriteLine("UNUSED_TABLE_BEFORE=" + Convert.ToHexString(liveUnusedTableBefore));

                    byte[] liveMasterKeyBefore = new byte[32];
                    Marshal.Copy(IntPtr.Add(baseAddr, blobRva + 24), liveMasterKeyBefore, 0, 32);
                    Console.WriteLine("MASTERKEY_ZERO_BEFORE=" + IsAllZero(liveMasterKeyBefore));

                    int unusedVal = UnusedType.Compute(9);
                    Console.WriteLine("UNUSED_VAL=" + unusedVal);

                    byte[] liveUnusedAfter = new byte[unusedIlSize];
                    Marshal.Copy(IntPtr.Add(baseAddr, unusedIlRva), liveUnusedAfter, 0, unusedIlSize);
                    Console.WriteLine("UNUSED_IL_AFTER=" + Convert.ToHexString(liveUnusedAfter));

                    int totalCount = int.Parse(args[7]);
                    int fullScrubLen = 40 + totalCount * 20;
                    byte[] liveFullScrub = new byte[fullScrubLen];
                    Marshal.Copy(IntPtr.Add(baseAddr, blobRva + 16), liveFullScrub, 0, fullScrubLen);
                    Console.WriteLine("FULL_BLOB_SCRUBBED=" + IsAllZero(liveFullScrub));

                    return 0;
                }

                private static bool IsAllZero(byte[] bytes)
                {
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        if (bytes[i] != 0)
                            return false;
                    }
                    return true;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "lazy-live-in");
        var outDir = Path.Combine(_dir, "lazy-live-out");
        Directory.CreateDirectory(outDir);
        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "LazyProofApp", source);
        var outputPath = Path.Combine(outDir, "LazyProofApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        WriteRuntimeConfig(outputPath);

        var pe = await File.ReadAllBytesAsync(outputPath);
        int unusedIlRva, unusedIlSize, usedIlRva, usedIlSize, blobRva, unusedTableStartByte, unusedTableByteLen, totalCount;
        string diskUnusedCipherHex, diskUsedCipherHex, diskUnusedTableCipherHex;

        using (var mod = ModuleDefMD.Load(pe))
        {
            var crypt = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
            var blobField = crypt.FindField("_blob").ShouldNotBeNull();
            blobRva = (int)blobField.RVA;
            var blobFileOff = (int)mod.Metadata.PEImage.ToFileOffset(blobField.RVA);
            pe.AsSpan(blobFileOff, MethodEncryptionMetadata.MagicLength)
                .SequenceEqual(MethodEncryptionMetadata.Magic).ShouldBeFalse();
            totalCount = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(blobFileOff + MethodEncryptionMetadata.CountOffset));

            var usedMethod = mod.Types.Single(t => t.Name == "UsedType").FindMethod("Compute").ShouldNotBeNull();
            var unusedType = mod.Types.Single(t => t.Name == "UnusedType");
            var unusedMethod = unusedType.FindMethod("Compute").ShouldNotBeNull();
            var unusedCctor = unusedType.FindStaticConstructor().ShouldNotBeNull();
            var unusedStartIndex = unusedCctor.Body.Instructions[0].GetLdcI4Value();
            var unusedGroupCount = unusedCctor.Body.Instructions[1].GetLdcI4Value();

            unusedTableStartByte = unusedStartIndex * MethodEncryptionMetadata.V2EntrySize;
            unusedTableByteLen = unusedGroupCount * MethodEncryptionMetadata.V2EntrySize;
            diskUnusedTableCipherHex = Convert.ToHexString(
                pe.AsSpan(blobFileOff + MethodEncryptionMetadata.V2HeaderSize + unusedTableStartByte, unusedTableByteLen));

            (usedIlRva, usedIlSize, diskUsedCipherHex) = ReadMethodIlSlice(mod, pe, usedMethod);
            (unusedIlRva, unusedIlSize, diskUnusedCipherHex) = ReadMethodIlSlice(mod, pe, unusedMethod);
        }

        var args = string.Join(' ',
            unusedIlRva,
            unusedIlSize,
            usedIlRva,
            usedIlSize,
            blobRva,
            unusedTableStartByte,
            unusedTableByteLen,
            totalCount);
        var (exit, stdout, stderr) = RunDotnet(outputPath, args);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");

        int expectedUsed = 7 * 13 + 41;
        for (int i = 0; i < 4; i++)
            expectedUsed ^= (i + 5);

        int expectedUnused = 9 * 29 - 17;
        for (int i = 0; i < 4; i++)
            expectedUnused += (i * 3);

        stdout.ShouldContain($"USED_VAL={expectedUsed}");
        stdout.ShouldContain($"UNUSED_IL_BEFORE={diskUnusedCipherHex}",
            customMessage: "UnusedType IL bytes in live memory must remain identical to the encrypted PE ciphertext before UnusedType is invoked.");
        stdout.ShouldContain($"UNUSED_TABLE_BEFORE={diskUnusedTableCipherHex}",
            customMessage: "UnusedType's v2 entry table slice must remain intact and encrypted until UnusedType decrypts.");
        stdout.ShouldContain("MASTERKEY_ZERO_BEFORE=True",
            customMessage: "Masked masterKey in _blob[24..56) must be scrubbed once the first group decrypts.");
        stdout.ShouldNotContain($"USED_IL={diskUsedCipherHex}",
            customMessage: "UsedType IL bytes must be decrypted after UsedType executes.");

        stdout.ShouldContain($"UNUSED_VAL={expectedUnused}");
        stdout.ShouldNotContain($"UNUSED_IL_AFTER={diskUnusedCipherHex}",
            customMessage: "UnusedType IL bytes must be decrypted after UnusedType is invoked.");
        stdout.ShouldContain("FULL_BLOB_SCRUBBED=True",
            customMessage: "Once all groups have decrypted, _blob header and entries must be completely scrubbed.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WindowsOnly")]
    public async Task LazyMethodEncryption_WithAntiTamperIntegrityBridge_PassesUntampered_AndFailsDecryptionWhenVerifyPatchedToRet(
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
                    Console.WriteLine("LAZY_SECRET=" + val);
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, $"lazy-bridge-in-{checkModuleInitializer}");
        var okDir = Path.Combine(_dir, $"lazy-bridge-ok-{checkModuleInitializer}");
        var patchedDir = Path.Combine(_dir, $"lazy-bridge-patched-{checkModuleInitializer}");
        Directory.CreateDirectory(okDir);
        Directory.CreateDirectory(patchedDir);

        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "LazyBridgeApp", source);
        var outputPath = Path.Combine(okDir, "LazyBridgeApp.exe");
        var patchedPath = Path.Combine(patchedDir, "LazyBridgeApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;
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
            crypt.FindMethod("DecryptBodies").ShouldBeNull();
            var decryptGroup = crypt.FindMethod("DecryptGroup").ShouldNotBeNull();
            decryptGroup.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is IMethod m &&
                m.Name == unmask.Name &&
                m.DeclaringType?.FullName == antiTamper.FullName).ShouldBeTrue();

            var rvaOffset = (int)mod.Metadata.PEImage.ToFileOffset(verify.RVA);
            var flags = pe[rvaOffset];
            var headerBytes = (flags & 0x03) == 0x03 ? ((pe[rvaOffset + 1] >> 4) * 4) : 1;
            verifyStartOffset = rvaOffset + headerBytes;
        }

        var (okExit, okOut, okErr) = RunDotnet(outputPath, string.Empty);
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain("LAZY_SECRET=4291");

        var patched = pe.ToArray();
        patched[verifyStartOffset] = 0x2A;
        await File.WriteAllBytesAsync(patchedPath, patched);
        WriteRuntimeConfig(patchedPath);

        var (patchedExit, patchedOut, _) = RunDotnet(patchedPath, string.Empty);
        patchedExit.ShouldNotBe(0);
        patchedOut.ShouldNotContain("LAZY_SECRET=4291");
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task LazyMethodEncryption_CombinedWithControlFlowAntiTamperAndRenaming_ExecutesInChildProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            internal static class AlphaLogic
            {
                static AlphaLogic()
                {
                    Seed = BetaLogic.Mix(3);
                }

                internal static readonly int Seed;

                internal static int Accumulate(int n)
                {
                    int total = Seed;
                    for (int i = 0; i < n; i++)
                    {
                        if ((i & 1) == 0)
                            total += i * 3 + 1;
                        else
                            total ^= i + 7;
                    }
                    return total;
                }
            }

            internal static class BetaLogic
            {
                internal static int Mix(int k) => k * 17 + 5;
            }

            public static class Program
            {
                public static int Main()
                {
                    int val = AlphaLogic.Accumulate(10);
                    Console.WriteLine("LAZY_COMBINED=" + val);
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "lazy-combined-in");
        var outDir = Path.Combine(_dir, "lazy-combined-out");
        Directory.CreateDirectory(outDir);
        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "LazyCombinedApp", source);
        var outputPath = Path.Combine(outDir, "LazyCombinedApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;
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
        WriteRuntimeConfig(outputPath);

        int expected = 3 * 17 + 5;
        for (int i = 0; i < 10; i++)
        {
            if ((i & 1) == 0)
                expected += i * 3 + 1;
            else
                expected ^= i + 7;
        }

        var (exit, stdout, stderr) = RunDotnet(outputPath, string.Empty);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain($"LAZY_COMBINED={expected}");
    }

    [Fact]
    public async Task LazyMethodEncryption_WithManagedLauncherPacker_DecryptsViaMethodImageDecryptorAndRunsEndToEnd()
    {
        const string source = """
            using System;

            public static class FirstWorker
            {
                public static int Step(int v) => v * 7 + 13;
            }

            public static class SecondWorker
            {
                public static int Step(int v) => v * 11 - 5;
            }

            public static class Program
            {
                public static int Main(string[] args)
                {
                    int a = FirstWorker.Step(4);
                    int b = SecondWorker.Step(5);
                    Console.WriteLine($"PACKED_LAZY={a}:{b}:{(args.Length > 0 ? args[0] : "none")}");
                    return 41;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "lazy-packed-in");
        var outDir = Path.Combine(_dir, "lazy-packed-out");
        Directory.CreateDirectory(outDir);
        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "LazyPackedApp", source);
        var outputPath = Path.Combine(outDir, "LazyPackedApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "portable";

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var launcherPath = ManagedLauncherPacker.LauncherPathFor(outputPath);
        File.Exists(launcherPath).ShouldBeTrue();

        var (exit, stdout, stderr) = RunDotnet(launcherPath, "w6");
        exit.ShouldBe(41, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain("PACKED_LAZY=41:50:w6");
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task LazyMethodEncryption_WithVirtualization_ExecutesDirectAndReflectionDispatchedTargetsInChildProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            public static class EncryptedDirectWorker
            {
                public static int Compute(int x)
                {
                    Span<int> buf = stackalloc int[1];
                    buf[0] = x * 17 + 9;
                    return buf[0] ^ 0x25;
                }
            }

            public sealed class EncryptedInstanceWorker
            {
                private readonly int _seed;

                public EncryptedInstanceWorker(int seed)
                {
                    Span<int> buf = stackalloc int[1];
                    buf[0] = seed + 100;
                    _seed = buf[0];
                }

                public int ReadScaled(int factor)
                {
                    Span<int> buf = stackalloc int[1];
                    buf[0] = (_seed * factor) - 7;
                    return buf[0];
                }
            }

            public static class NeverTouchedWorker
            {
                public static int DeadCalc(int x)
                {
                    Span<int> buf = stackalloc int[1];
                    buf[0] = x * 31 + 11;
                    return buf[0];
                }
            }

            public static class OuterScope
            {
                private sealed class NestedSecret
                {
                    public static int Calc(int delta)
                    {
                        Span<int> buf = stackalloc int[1];
                        buf[0] = delta * 7 + 3;
                        return buf[0];
                    }
                }

                public static int VirtualizedCaller(int x)
                {
                    int acc = EncryptedDirectWorker.Compute(x);
                    var instance = new EncryptedInstanceWorker(x);
                    acc += instance.ReadScaled(3);
                    for (int i = 0; i < 2; i++)
                        acc += NestedSecret.Calc(i + 1);
                    return acc;
                }
            }

            public static class Program
            {
                public static int Main()
                {
                    int total = OuterScope.VirtualizedCaller(5);
                    Console.WriteLine("VM_LAZY_TOTAL=" + total);
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "lazy-vm-in");
        var outDir = Path.Combine(_dir, "lazy-vm-out");
        Directory.CreateDirectory(outDir);
        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "LazyVmApp", source);
        var outputPath = Path.Combine(outDir, "LazyVmApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Virtualization.Enabled = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();

        // Check pre-PE-encryption IL to confirm VirtualizedCaller was encoded into Obfy.Runtime.Vm.Run.
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var preCtx = await processor.LoadAsync(inputPath, settings);
        var preRes = await pipeline.ExecuteAsync(preCtx);
        preRes.Success.ShouldBeTrue(preRes.ErrorMessage);
        var preMod = preCtx.RequireModule();
        var preVm = preMod.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
        var preRun = preVm.FindMethod("Run").ShouldNotBeNull();
        var preCaller = preMod.Types.Single(t => t.Name == "OuterScope").FindMethod("VirtualizedCaller").ShouldNotBeNull();
        preCaller.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call &&
            i.Operand is IMethod m &&
            m.DeclaringType?.FullName == preVm.FullName &&
            m.Name == preRun.Name).ShouldBeTrue("VirtualizedCaller must run inside Obfy.Runtime.Vm.");

        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        WriteRuntimeConfig(outputPath);

        using (var outMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            var vm = outMod.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var crypt = outMod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
            var decryptGroup = crypt.FindMethod("DecryptGroup").ShouldNotBeNull();

            // Direct static dispatch helpers (<dm_*>/<dc_*>) must be instrumented with DecryptGroup.
            var vmDirectCalls = vm.Methods
                .Where(m => m.HasBody && (m.Name.String.StartsWith("<dm_", StringComparison.Ordinal) ||
                                          m.Name.String.StartsWith("<dc_", StringComparison.Ordinal)))
                .SelectMany(m => m.Body.Instructions)
                .Count(i => i.OpCode == OpCodes.Call &&
                            i.Operand is IMethod callee &&
                            callee.DeclaringType?.FullName == crypt.FullName &&
                            callee.Name == decryptGroup.Name);
            vmDirectCalls.ShouldBeGreaterThanOrEqualTo(3);

            // Reflection-dispatched NestedSecret (nested private type) has no <dm_*> helper, so <Module>.cctor
            // must eagerly decrypt both Program and NestedSecret (2 calls), leaving direct workers & NeverTouchedWorker lazy.
            var moduleCctor = outMod.GlobalType.FindStaticConstructor().ShouldNotBeNull();
            var eagerCalls = moduleCctor.Body.Instructions
                .Count(i => i.OpCode == OpCodes.Call &&
                            i.Operand is IMethod m &&
                            m.DeclaringType?.FullName == crypt.FullName &&
                            m.Name == decryptGroup.Name);
            eagerCalls.ShouldBe(2);
        }

        int expected = ((5 * 17 + 9) ^ 0x25) + ((5 + 100) * 3 - 7) + (1 * 7 + 3) + (2 * 7 + 3);
        var (exit, stdout, stderr) = RunDotnet(outputPath, string.Empty);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain($"VM_LAZY_TOTAL={expected}");
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task LazyMethodEncryption_WithStructDefaultInterfaceConstrainedAndMethodSpec_ExecutesInChildProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            public interface IFoo
            {
                int Compute(int x);
            }

            public struct ValueWorker : IFoo
            {
                public int Offset;

                public int Compute(int x)
                {
                    int r = (Offset + x) * 19 + 7;
                    return r ^ 0x13;
                }

                public override string ToString()
                {
                    return "VW:" + Compute(3);
                }
            }

            public static class GenericHolder
            {
                public static int InnerSecret(int x) => x * 23 + 11;

                public static T EchoAndCompute<T>(T value, out int secret)
                {
                    secret = InnerSecret(4);
                    return value;
                }
            }

            public static class Program
            {
                private static int CallViaInterface<TFoo>(TFoo target, int x) where TFoo : IFoo
                    => target.Compute(x);

                public static int Main()
                {
                    IFoo boxedDefault = default(ValueWorker);
                    int viaBoxedDefault = boxedDefault.Compute(5);

                    ValueWorker s = default;
                    int viaConstrainedGeneric = CallViaInterface(s, 6);
                    string viaConstrainedOverride = s.ToString();

                    string tag = GenericHolder.EchoAndCompute<string>("OK", out int genericSecret);
                    Console.WriteLine($"STRUCT_LAZY={viaBoxedDefault}:{viaConstrainedGeneric}:{viaConstrainedOverride}:{tag}:{genericSecret}");
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "lazy-struct-in");
        var outDir = Path.Combine(_dir, "lazy-struct-out");
        Directory.CreateDirectory(outDir);
        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "LazyStructSpecApp", source);
        var outputPath = Path.Combine(outDir, "LazyStructSpecApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();

        // Check pre-PE-encryption IL to confirm Program.Main instrumented the MethodSpec call site.
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var preCtx = await processor.LoadAsync(inputPath, settings);
        var preRes = await pipeline.ExecuteAsync(preCtx);
        preRes.Success.ShouldBeTrue(preRes.ErrorMessage);
        var preMod = preCtx.RequireModule();
        var preCrypt = preMod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
        var preDecryptGroup = preCrypt.FindMethod("DecryptGroup").ShouldNotBeNull();
        var preMain = preMod.Types.Single(t => t.Name == "Program").FindMethod("Main").ShouldNotBeNull();
        preMain.Body.Instructions
            .Count(i => i.OpCode == OpCodes.Call &&
                        i.Operand is IMethod m &&
                        m.DeclaringType?.FullName == preCrypt.FullName &&
                        m.Name == preDecryptGroup.Name)
            .ShouldBe(1);

        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        WriteRuntimeConfig(outputPath);

        using (var outMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            var crypt = outMod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
            var decryptGroup = crypt.FindMethod("DecryptGroup").ShouldNotBeNull();
            var moduleCctor = outMod.GlobalType.FindStaticConstructor().ShouldNotBeNull();

            // Both Program (entry type) and ValueWorker (IsValueType) must be eagerly decrypted in <Module>.cctor,
            // while GenericHolder remains lazily decrypted at the MethodSpec call site in Program.Main.
            var eagerCalls = moduleCctor.Body.Instructions
                .Count(i => i.OpCode == OpCodes.Call &&
                            i.Operand is IMethod m &&
                            m.DeclaringType?.FullName == crypt.FullName &&
                            m.Name == decryptGroup.Name);
            eagerCalls.ShouldBe(2);
        }

        int expectedBoxed = (5 * 19 + 7) ^ 0x13;
        int expectedGenericIface = (6 * 19 + 7) ^ 0x13;
        int expectedToString = (3 * 19 + 7) ^ 0x13;
        int expectedSecret = 4 * 23 + 11;
        var (exit, stdout, stderr) = RunDotnet(outputPath, string.Empty);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain($"STRUCT_LAZY={expectedBoxed}:{expectedGenericIface}:VW:{expectedToString}:OK:{expectedSecret}");
    }

    [Fact]
    public async Task LazyMethodEncryption_InstrumentsConstrainedRefTypeAndMethodSpec_OnDirectUnitPass()
    {
        const string source = """
            public class ConstrainedTarget
            {
                public override string ToString() => "CT:" + Helper(2);
                public static int Helper(int x) => x * 17 + 5;
            }

            public static class Caller
            {
                public static int Main() => 0;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, "ConstrainedIlProbe", source);
        using var mod = ModuleDefMD.Load(await File.ReadAllBytesAsync(inputPath));
        var targetType = mod.Types.Single(t => t.Name == "ConstrainedTarget");
        var callerType = mod.Types.Single(t => t.Name == "Caller");

        var objectToString = new MemberRefUser(
            mod,
            "ToString",
            MethodSig.CreateInstance(mod.CorLibTypes.String),
            FrameworkReferences.Type(mod, "System", "Object"));

        var probeLocal = new Local(new ClassSig(targetType));
        var probeMethod = new MethodDefUser(
            "InvokeConstrained",
            MethodSig.CreateStatic(mod.CorLibTypes.String, new ClassSig(targetType)),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        body.Variables.Add(probeLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, probeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, probeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Constrained, targetType));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, objectToString));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        probeMethod.Body = body;
        callerType.Methods.Add(probeMethod);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;

        var context = PipelineContext.ForAssembly(mod, settings);
        var result = await new MethodEncryptionObfuscator(NullLogger<MethodEncryptionObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var crypt = mod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
        var decryptGroup = crypt.FindMethod("DecryptGroup").ShouldNotBeNull();

        var instrs = probeMethod.Body.Instructions;
        var constrainedIdx = instrs.IndexOf(instrs.Single(i => i.OpCode == OpCodes.Constrained));
        constrainedIdx.ShouldBeGreaterThanOrEqualTo(4);
        instrs[constrainedIdx - 1].OpCode.ShouldBe(OpCodes.Call);
        instrs[constrainedIdx - 1].Operand.ShouldBe(decryptGroup);
        instrs[constrainedIdx + 1].OpCode.ShouldBe(OpCodes.Callvirt);
    }

    [Fact]
    public async Task LazyMethodEncryption_OnClassLibrary_EmitsWarningAndFallsBackToBulkDecryption()
    {
        const string libSource = """
            public static class LibraryWorker
            {
                public static int Compute(int x)
                {
                    int acc = x * 23 + 19;
                    for (int i = 0; i < 3; i++)
                        acc ^= (i + 7);
                    return acc;
                }
            }
            """;

        var libIn = CoreServicesTestSupport.CompileLibrary(_dir, "LazyFallbackLib", libSource);
        var libOut = Path.Combine(_dir, "LazyFallbackLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.LazyMethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(libIn, libOut, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        result.Warnings.ShouldContain(w => w.Contains(
            "Lazy method encryption requires an executable entry point; falling back to module-initializer decryption for library assemblies.",
            StringComparison.Ordinal));

        using (var outMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(libOut)))
        {
            var crypt = outMod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
            crypt.FindMethod("DecryptBodies").ShouldNotBeNull();
            crypt.FindMethod("DecryptGroup").ShouldBeNull();

            var moduleCctor = outMod.GlobalType.FindStaticConstructor().ShouldNotBeNull();
            moduleCctor.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is IMethod m &&
                m.DeclaringType?.FullName == crypt.FullName &&
                m.Name == "DecryptBodies").ShouldBeTrue();
        }

        if (OperatingSystem.IsWindows())
        {
            const string driverSource = """
                using System;
                using System.Reflection;

                public static class Driver
                {
                    public static int Main(string[] args)
                    {
                        var asm = Assembly.LoadFrom(args[0]);
                        var val = (int)asm.GetType("LibraryWorker")!.GetMethod("Compute")!.Invoke(null, new object[] { 6 })!;
                        Console.WriteLine("LIB_VAL=" + val);
                        return 0;
                    }
                }
                """;
            var driverPath = CoreServicesTestSupport.CompileExe(_dir, "LazyFallbackDriver", driverSource);
            WriteRuntimeConfig(driverPath);

            int expected = 6 * 23 + 19;
            for (int i = 0; i < 3; i++)
                expected ^= (i + 7);

            var (exit, stdout, stderr) = RunDotnet(driverPath, $"\"{libOut}\"");
            exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
            stdout.ShouldContain($"LIB_VAL={expected}");
        }
    }

    #endregion

    #region OBF-030: ManagedLauncherPacker Completion

    [Fact]
    public async Task ManagedLauncherPacker_DeflateCompressesPayload_HidesDebugInfo_EncryptsConstants_UsesPinnedZeroMemory_AndRuns()
    {
        var inDir = Path.Combine(_dir, "packer-complete-in");
        var outDir = Path.Combine(_dir, "packer-complete-out");
        Directory.CreateDirectory(outDir);

        // Emit repetitive structured methods so Deflate shrinks the payload well below uncompressed size.
        var builder = new System.Text.StringBuilder("""
            using System;
            public static class Program
            {
                public static int Main(string[] args)
                {
                    int acc = ComputeBlock0(5) + ComputeBlock1(7);
                    Console.WriteLine("PACKER_COMPLETE=" + acc + ":" + (args.Length > 0 ? args[0] : "none"));
                    return 53;
                }
            """);
        for (var i = 0; i < 40; i++)
        {
            builder.AppendLine($$"""
                public static int ComputeBlock{{i}}(int x)
                {
                    int acc = x * {{i + 3}} + {{i * 11 + 7}};
                    for (int j = 0; j < 6; j++)
                        acc = (acc ^ (j * 13 + {{i + 1}})) + 17;
                    return acc;
                }
            """);
        }
        builder.AppendLine("}");

        var inputPath = CoreServicesTestSupport.CompileExe(inDir, "CompressApp", builder.ToString());
        var outputPath = Path.Combine(outDir, "CompressApp.exe");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            Protection = { MethodEncryption = true },
            Packing = { Enabled = true, Rid = "portable" }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var launcherPath = ManagedLauncherPacker.LauncherPathFor(outputPath);
        File.Exists(launcherPath).ShouldBeTrue();
        File.Exists(Path.ChangeExtension(launcherPath, ".pdb")).ShouldBeFalse();

        var launcherBytes = await File.ReadAllBytesAsync(launcherPath);
        var payloadBytes = await File.ReadAllBytesAsync(outputPath);

        using (var launcherMod = ModuleDefMD.Load(launcherBytes))
        {
            // 1. Embedded resource is Deflate-compressed BEFORE AES-256-GCM encryption (no MZ header, smaller than uncompressed).
            var resource = launcherMod.Resources.OfType<EmbeddedResource>().ShouldHaveSingleItem();
            var resBytes = resource.CreateReader().ToArray();
            resBytes.Length.ShouldBeGreaterThan(12 + 16 + 4);
            resBytes.Length.ShouldBeLessThan(payloadBytes.Length,
                "Deflate-compressed + AES-GCM encrypted payload resource must be smaller than the uncompressed PE.");
            (resBytes[0] == (byte)'M' && resBytes[1] == (byte)'Z').ShouldBeFalse();

            // 2. MetadataRemoval stripped DebuggableAttribute from assembly & module.
            launcherMod.CustomAttributes.Any(a => a.TypeFullName.EndsWith("DebuggableAttribute", StringComparison.Ordinal))
                .ShouldBeFalse();
            launcherMod.Assembly?.CustomAttributes.Any(a => a.TypeFullName.EndsWith("DebuggableAttribute", StringComparison.Ordinal))
                .ShouldBeFalse();

            // 3. ConstantEncryption obscured MethodImageDecryptor's ARX magic constants in launcher IL
            //    (injected <StringDecryptor>/<ConstantDecryptor> XOR helpers from DecryptorIl still use 0x9E3779B9 alongside 0xC2B2AE35).
            var allLdcI4 = launcherMod.Types
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Where(i => i.IsLdcI4())
                .Select(i => i.GetLdcI4Value())
                .ToHashSet();
            allLdcI4.ShouldNotContain(unchecked((int)0x7FEB352Du));
            allLdcI4.ShouldNotContain(unchecked((int)0xA5C3F19Du));
            allLdcI4.ShouldNotContain(unchecked((int)0x3D6E7B21u));

            var nonHelperLdcI4 = launcherMod.Types
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .Where(m => !m.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == unchecked((int)0xC2B2AE35u)))
                .SelectMany(m => m.Body.Instructions)
                .Where(i => i.IsLdcI4())
                .Select(i => i.GetLdcI4Value())
                .ToHashSet();
            nonHelperLdcI4.ShouldNotContain(unchecked((int)0x9E3779B9u));
            nonHelperLdcI4.ShouldNotContain(unchecked((int)0x85EBCA6Bu));

            // 4. Launcher uses pinned allocations (GC.AllocateArray), CryptographicOperations.ZeroMemory, and DeflateStream.
            var calledRefs = launcherMod.Types
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand)
                .OfType<IMemberRef>()
                .Select(m => $"{m.DeclaringType?.Name}::{m.Name}")
                .ToHashSet(StringComparer.Ordinal);
            calledRefs.ShouldContain("GC::AllocateArray");
            calledRefs.ShouldContain("CryptographicOperations::ZeroMemory");
            calledRefs.Any(r => r.StartsWith("DeflateStream::", StringComparison.Ordinal)).ShouldBeTrue();
        }

        // 5. Launcher executes cleanly end-to-end.
        var (exit, stdout, stderr) = RunDotnet(launcherPath, "zip9");
        exit.ShouldBe(53, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain("PACKER_COMPLETE=");
        stdout.ShouldContain(":zip9");
    }

    #endregion

    #region Helpers

    private static (int IlRva, int IlSize, string HexCipher) ReadMethodIlSlice(
        ModuleDefMD mod,
        byte[] pe,
        MethodDef method)
    {
        var methodRva = (int)method.RVA;
        var fileOff = (int)mod.Metadata.PEImage.ToFileOffset(method.RVA);
        var flags = pe[fileOff];
        int headerSize;
        int ilSize;
        if ((flags & 0x03) == 0x02)
        {
            headerSize = 1;
            ilSize = flags >> 2;
        }
        else
        {
            headerSize = ((pe[fileOff + 1] >> 4) & 0xF) * 4;
            ilSize = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(fileOff + 4));
        }

        return (methodRva + headerSize, ilSize, Convert.ToHexString(pe.AsSpan(fileOff + headerSize, ilSize)));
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
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue("Child process timed out.");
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

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Obfy.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not locate Obfy.sln from {AppContext.BaseDirectory}");
    }

    #endregion
}
