using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Autofac;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Runtime;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave11JitHookTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave11-jit");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Settings_JitHookMethodEncryption_DefaultsFalse_Clones_AndResetsOnlyOnNonCustomPresets()
    {
        var settings = new ObfySettings();
        settings.Protection.JitHookMethodEncryption.ShouldBeFalse();

        settings.Level = ObfuscationLevel.Custom;
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;

        var cloned = settings.Clone();
        cloned.Protection.JitHookMethodEncryption.ShouldBeTrue();
        cloned.Protection.JitHookMethodEncryption = false;
        settings.Protection.JitHookMethodEncryption.ShouldBeTrue();

        var customApplied = settings.Clone();
        customApplied.Level = ObfuscationLevel.Custom;
        customApplied.ApplyLevel();
        customApplied.Protection.JitHookMethodEncryption.ShouldBeTrue();

        foreach (var preset in new[] { ObfuscationLevel.Minimal, ObfuscationLevel.Standard, ObfuscationLevel.Aggressive })
        {
            var applied = settings.Clone();
            applied.Level = preset;
            applied.ApplyLevel();
            applied.Protection.JitHookMethodEncryption.ShouldBeFalse(
                $"Applying preset {preset} must reset JitHookMethodEncryption back to false.");
        }
    }

    [Theory]
    [InlineData("minimal")]
    [InlineData("standard")]
    [InlineData("aggressive")]
    public void ObfyConfigLoader_JitHookMethodEncryption_LoadsWithoutUnknownKeys_AndMarksDiffersFromPreset(string level)
    {
        var json = $$"""
            {
              "level": "{{level}}",
              "protection": {
                "methodEncryption": true,
                "jitHookMethodEncryption": true
              }
            }
            """;

        var loaded = ObfyConfigLoader.LoadFromJson(json);
        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.Protection.MethodEncryption.ShouldBeTrue();
        loaded.Settings.Protection.JitHookMethodEncryption.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue();
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public void RuntimeProfileGating_DisablesJitHookMethodEncryptionOnUnsupportedProfiles(RuntimeProfile profile)
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            Protection =
            {
                MethodEncryption = true,
                JitHookMethodEncryption = true
            },
            Packing =
            {
                Enabled = true,
                Rid = "win-x64"
            }
        };
        var warnings = new List<string>();

        RuntimeProfileGating.Apply(settings, warnings);

        settings.Protection.MethodEncryption.ShouldBeFalse();
        settings.Protection.JitHookMethodEncryption.ShouldBeFalse();
        warnings.ShouldContain(w => w.Contains("JIT-hook method encryption disabled", StringComparison.OrdinalIgnoreCase));
        warnings.ShouldNotContain(w => w.Contains("requires native win-x64 packing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RuntimeProfileGating_WarnsWhenJitHookWithoutMethodEncryption_OrWithoutNativeWin64Packing()
    {
        var noMethodEnc = new ObfySettings
        {
            Protection = { MethodEncryption = false, JitHookMethodEncryption = true },
            Packing = { Enabled = true, Rid = "win-x64" }
        };
        var warnings1 = new List<string>();
        RuntimeProfileGating.Apply(noMethodEnc, warnings1);
        warnings1.ShouldContain(w => w.Contains("jitHookMethodEncryption is ignored", StringComparison.OrdinalIgnoreCase));

        var noPacking = new ObfySettings
        {
            Protection = { MethodEncryption = true, JitHookMethodEncryption = true },
            Packing = { Enabled = false, Rid = "win-x64" }
        };
        var warnings2 = new List<string>();
        RuntimeProfileGating.Apply(noPacking, warnings2);
        noPacking.Protection.JitHookMethodEncryption.ShouldBeFalse();
        warnings2.Count(w => w.Contains("requires native win-x64 packing", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);

        var portable = new ObfySettings
        {
            Protection = { MethodEncryption = true, JitHookMethodEncryption = true },
            Packing = { Enabled = true, Rid = "portable" }
        };
        var warnings3 = new List<string>();
        RuntimeProfileGating.Apply(portable, warnings3);
        portable.Protection.JitHookMethodEncryption.ShouldBeFalse();
        warnings3.Count(w => w.Contains("requires native win-x64 packing", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
    }

    [Fact]
    public async Task ObfuscateAsync_JitHookWithoutNativeWin64Packing_EmitsSingleFallbackWarning()
    {
        const string source = """
            public static class Program
            {
                public static int Main() => Helper(21);
                public static int Helper(int x) => x * 2;
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave11SingleWarn", source);
        var output = Path.Combine(_dir, "Wave11SingleWarn.out.exe");
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Warnings.Count(w => w.Contains("requires native win-x64 packing", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
    }

    [Fact]
    public void BuildJitTablePayload_RejectsZeroIlSize_AndInvalidCipherHash_WithoutMutatingMasterKey()
    {
        var module = new ModuleDefUser("Wave11Validation");
        var type = new TypeDefUser("Program", module.CorLibTypes.Object.TypeDefOrRef);
        var method = new MethodDefUser("M", MethodSig.CreateStatic(module.CorLibTypes.Void), MethodAttributes.Public | MethodAttributes.Static);
        type.Methods.Add(method);
        module.Types.Add(type);

        var key = Enumerable.Range(1, MethodEncryptionMetadata.MasterKeySize).Select(i => (byte)i).ToArray();
        var metadata = new MethodEncryptionMetadata([new EncryptedMethodBody(method, 1u, 2u)], key)
        {
            IsJitHook = true
        };

        // Zero IL size rejected before allocation/copy.
        metadata.JitEntries.Add(new JitHookMethodRecord(0u, new byte[32], 1u, 2u));
        Should.Throw<InvalidOperationException>(() => NativePacker.BuildJitTablePayload(new byte[16], metadata))
            .Message.ShouldContain("empty IL body size");
        metadata.MasterKey.ShouldBe(key);

        // Invalid hash length rejected before allocation/copy.
        metadata.JitEntries.Clear();
        metadata.JitEntries.Add(new JitHookMethodRecord(12u, new byte[31], 1u, 2u));
        Should.Throw<InvalidOperationException>(() => NativePacker.BuildJitTablePayload(new byte[16], metadata))
            .Message.ShouldContain("32-byte ciphertext SHA-256");
        metadata.MasterKey.ShouldBe(key);
    }

    [Fact]
    public async Task MethodEncryption_JitHook_FallbacksAndSupersedesLazy_AndSkipsNestedInGenericOuterType()
    {
        const string libSource = """
            public static class LibHelper
            {
                public static int Compute(int x) => x * 7 + 3;
            }
            """;

        var libPath = CoreServicesTestSupport.CompileLibrary(_dir, "Wave11Lib", libSource);
        var libOut = Path.Combine(_dir, "Wave11Lib.out.dll");

        var libSettings = CoreServicesTestSupport.AllOff();
        libSettings.Protection.MethodEncryption = true;
        libSettings.Protection.JitHookMethodEncryption = true;
        libSettings.Packing.Enabled = true;
        libSettings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var libCtx = await processor.LoadAsync(libPath, libSettings);
        var libRes = await pipeline.ExecuteAsync(libCtx);
        libRes.Success.ShouldBeTrue(libRes.ErrorMessage);
        libCtx.Warnings.ShouldContain(w => w.Contains("requires an executable entry point", StringComparison.OrdinalIgnoreCase));
        libCtx.MethodEncryptionMetadata.ShouldNotBeNull();
        libCtx.MethodEncryptionMetadata!.IsJitHook.ShouldBeFalse();
        libCtx.Module!.Types.Any(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").ShouldBeTrue();
        await processor.SaveAsync(libCtx, libOut);

        // Portable packing fallback
        const string appSource = """
            using System.Runtime.CompilerServices;

            public class OuterGeneric<T>
            {
                public static class NestedInsideGeneric
                {
                    public static int Compute(int x) => x + 11;
                }
            }

            public static class InlineTarget
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public static int Calc(int x) => (x * 5) + 3;
            }

            public static class Program
            {
                public static int Main() => OuterGeneric<int>.NestedInsideGeneric.Compute(5) + InlineTarget.Calc(2);
            }
            """;

        var appPath = CoreServicesTestSupport.CompileExe(_dir, "Wave11PortableFallback", appSource);
        var portableSettings = CoreServicesTestSupport.AllOff();
        portableSettings.Protection.MethodEncryption = true;
        portableSettings.Protection.JitHookMethodEncryption = true;
        portableSettings.Packing.Enabled = true;
        portableSettings.Packing.Rid = "portable";

        var portCtx = await processor.LoadAsync(appPath, portableSettings);
        var portRes = await pipeline.ExecuteAsync(portCtx);
        portRes.Success.ShouldBeTrue(portRes.ErrorMessage);
        portCtx.Warnings.ShouldContain(w => w.Contains("requires native win-x64 packing", StringComparison.OrdinalIgnoreCase));
        portCtx.MethodEncryptionMetadata.ShouldNotBeNull();
        portCtx.MethodEncryptionMetadata!.IsJitHook.ShouldBeFalse();
        portCtx.MethodEncryptionMetadata.Entries.ShouldNotContain(e => e.Method.DeclaringType.Name == "NestedInsideGeneric");
        portCtx.SkippedItems.ShouldContain(s => s.ItemName.Contains("NestedInsideGeneric", StringComparison.Ordinal));
        portCtx.Module!.Dispose();

        // LazyMethodEncryption clears AggressiveInlining and sets NoInlining.
        var lazySettings = CoreServicesTestSupport.AllOff();
        lazySettings.Protection.MethodEncryption = true;
        lazySettings.Protection.LazyMethodEncryption = true;

        var lazyCtx = await processor.LoadAsync(appPath, lazySettings);
        var lazyRes = await pipeline.ExecuteAsync(lazyCtx);
        lazyRes.Success.ShouldBeTrue(lazyRes.ErrorMessage);
        var lazyCalc = lazyCtx.Module!.Types.Single(t => t.Name == "InlineTarget").FindMethod("Calc")!;
        (lazyCalc.ImplAttributes & MethodImplAttributes.AggressiveInlining).ShouldBe((MethodImplAttributes)0);
        (lazyCalc.ImplAttributes & MethodImplAttributes.NoInlining).ShouldBe(MethodImplAttributes.NoInlining);
        lazyCtx.Module.Dispose();

        // Supersedes lazyMethodEncryption when native win-x64 packing is enabled
        var superSettings = CoreServicesTestSupport.AllOff();
        superSettings.Protection.MethodEncryption = true;
        superSettings.Protection.LazyMethodEncryption = true;
        superSettings.Protection.JitHookMethodEncryption = true;
        superSettings.Packing.Enabled = true;
        superSettings.Packing.Rid = "win-x64";

        var superCtx = await processor.LoadAsync(appPath, superSettings);
        var superRes = await pipeline.ExecuteAsync(superCtx);
        superRes.Success.ShouldBeTrue(superRes.ErrorMessage);
        superCtx.Warnings.ShouldContain(w => w.Contains("supersedes lazyMethodEncryption", StringComparison.OrdinalIgnoreCase));
        superCtx.MethodEncryptionMetadata.ShouldNotBeNull();
        superCtx.MethodEncryptionMetadata!.IsJitHook.ShouldBeTrue();
        superCtx.MethodEncryptionMetadata.Entries.ShouldNotContain(e => e.Method.DeclaringType.Name == "NestedInsideGeneric");
        superCtx.Module!.Types.Any(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").ShouldBeFalse();
        var jitCalc = superCtx.Module.Types.Single(t => t.Name == "InlineTarget").FindMethod("Calc")!;
        (jitCalc.ImplAttributes & MethodImplAttributes.AggressiveInlining).ShouldBe((MethodImplAttributes)0);
        (jitCalc.ImplAttributes & MethodImplAttributes.NoInlining).ShouldBe(MethodImplAttributes.NoInlining);
        superCtx.Module.Dispose();
    }

    [Fact]
    public async Task JitHook_PrePackPe_Ojt1WireFormat_AndNativeHostGuards()
    {
        const string source = """
            using System.Runtime.CompilerServices;

            public static class Targets
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public static int Small(int x) => (x * 13) + 7;
                public static int DuplicateA(int x) => (x * 3) + 9;
                public static int DuplicateB(int x) => (x * 3) + 9;
            }

            public static class Program
            {
                public static int Main() => Targets.Small(2) + Targets.DuplicateA(1) + Targets.DuplicateB(1);
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave11WireApp", source);
        var prePack = Path.Combine(_dir, "Wave11WireApp.prepack.exe");
        var packed = Path.Combine(_dir, "Wave11WireApp.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var ctx = await processor.LoadAsync(input, settings);
        var pipeRes = await pipeline.ExecuteAsync(ctx);
        pipeRes.Success.ShouldBeTrue(pipeRes.ErrorMessage);

        ctx.MethodEncryptionMetadata.ShouldNotBeNull();
        ctx.MethodEncryptionMetadata!.IsJitHook.ShouldBeTrue();
        await processor.SaveAsync(ctx, prePack);

        // SaveAsync must retain master key & JitEntries for NativePacker.
        ctx.MethodEncryptionMetadata.MasterKey.ShouldNotBeNull();
        ctx.MethodEncryptionMetadata.JitEntries.Count.ShouldBe(ctx.MethodEncryptionMetadata.Entries.Count);

        var prePackBytes = await File.ReadAllBytesAsync(prePack);
        prePackBytes.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);

        // MethodImageDecryptor.Decrypt must be a complete no-op on a JitHook pre-pack PE.
        var decryptCopy = (byte[])prePackBytes.Clone();
        MethodImageDecryptor.Decrypt(decryptCopy);
        decryptCopy.ShouldBe(prePackBytes);

        byte[] origDupA;
        byte[] origDupB;
        using (var origMod = ModuleDefMD.Load(input))
        {
            origDupA = ReadMethodIlBytes(File.ReadAllBytes(input), origMod, "Targets", "DuplicateA");
            origDupB = ReadMethodIlBytes(File.ReadAllBytes(input), origMod, "Targets", "DuplicateB");
        }
        origDupA.ShouldBe(origDupB);

        byte[] encDupA;
        byte[] encDupB;
        using (var mod = ModuleDefMD.Load(prePackBytes))
        {
            mod.Types.Any(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").ShouldBeFalse();
            var targets = mod.Types.Single(t => t.Name == "Targets");
            foreach (var m in targets.Methods)
            {
                (m.ImplAttributes & MethodImplAttributes.AggressiveInlining).ShouldBe((MethodImplAttributes)0);
                (m.ImplAttributes & MethodImplAttributes.NoInlining).ShouldBe(MethodImplAttributes.NoInlining);
            }

            encDupA = ReadMethodIlBytes(prePackBytes, mod, "Targets", "DuplicateA");
            encDupB = ReadMethodIlBytes(prePackBytes, mod, "Targets", "DuplicateB");
        }
        encDupA.ShouldNotBe(origDupA);
        encDupB.ShouldNotBe(origDupB);
        encDupA.ShouldNotBe(encDupB);

        var ojt1Payload = NativePacker.BuildJitTablePayload(prePackBytes, ctx.MethodEncryptionMetadata);
        BinaryPrimitives.ReadUInt32LittleEndian(ojt1Payload.AsSpan(0)).ShouldBe(NativePacker.JitTableHeader.Magic);
        BinaryPrimitives.ReadUInt32LittleEndian(ojt1Payload.AsSpan(4)).ShouldBe(NativePacker.JitTableHeader.Version);
        var entryCount = BinaryPrimitives.ReadUInt32LittleEndian(ojt1Payload.AsSpan(8));
        var peLen = BinaryPrimitives.ReadUInt32LittleEndian(ojt1Payload.AsSpan(12));
        entryCount.ShouldBe((uint)ctx.MethodEncryptionMetadata.JitEntries.Count);
        peLen.ShouldBe((uint)prePackBytes.Length);

        uint prevSize = 0;
        for (var i = 0; i < entryCount; i++)
        {
            var off = NativePacker.JitTableHeader.HeaderSize + i * NativePacker.JitTableHeader.EntrySize;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(ojt1Payload.AsSpan(off));
            size.ShouldBeGreaterThanOrEqualTo(prevSize);
            prevSize = size;
        }

        // Pack clears master key & JitEntries in finally.
        File.Copy(prePack, packed);
        NativePacker.Pack(packed, settings, input, ctx.MethodEncryptionMetadata);
        ctx.MethodEncryptionMetadata.JitEntries.Count.ShouldBe(0);
        ctx.MethodEncryptionMetadata.MasterKey!.ShouldAllBe(b => b == 0);

        var packedBytes = await File.ReadAllBytesAsync(packed);
        var overlayOffset = FindOverlayOffset(packedBytes);
        overlayOffset.ShouldBeGreaterThanOrEqualTo(0);
        var header = packedBytes.AsSpan(overlayOffset, NativePacker.OverlayHeader.Size);
        NativePacker.OverlayHeader.Size.ShouldBe(148);
        BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.VersionOffset..]).ShouldBe(3u);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.FlagsOffset..]);
        (flags & NativePacker.OverlayHeader.FlagJitHook).ShouldBe(NativePacker.OverlayHeader.FlagJitHook);

        // Verify native host guards: zero plaintext sensitive strings and zero FILE_SHARE_WRITE.
        var exe = LoadEmbeddedNativeHost();
        string[] forbiddenStrings =
        [
            "ObfyPackedWarmup",
            "clrjit.dll",
            "getJit",
            "DOTNET_JitName",
            "COMPlus_JitName",
            "DOTNET_AltJit",
            "COMPlus_AltJit",
            "DOTNET_AltJitName",
            "COMPlus_AltJitName"
        ];
        foreach (var text in forbiddenStrings)
        {
            exe.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text))
                .ShouldBe(-1, $"UTF-8 '{text}' must not appear in Obfy.NativeHost.exe");
            exe.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text))
                .ShouldBe(-1, $"UTF-16LE '{text}' must not appear in Obfy.NativeHost.exe");
        }

        var hostC = File.ReadAllText(Path.Combine(RepoRoot(), "Src", "Obfy.NativeHost", "host.c"));
        hostC.ShouldNotContain("FILE_SHARE_WRITE");
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task JitHook_TamperedOverlayAndCorruptOjt1Header_FailClosed()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("SHOULD_NOT_RUN");
                    return 0;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave11TamperApp", source);
        var prePack = Path.Combine(_dir, "Wave11TamperApp.prepack.exe");
        var packed = Path.Combine(_dir, "Wave11TamperApp.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var ctx = await processor.LoadAsync(input, settings);
        (await pipeline.ExecuteAsync(ctx)).Success.ShouldBeTrue();
        await processor.SaveAsync(ctx, prePack);

        var prePackBytes = await File.ReadAllBytesAsync(prePack);
        var validOjt1 = NativePacker.BuildJitTablePayload(prePackBytes, ctx.MethodEncryptionMetadata!);
        ctx.MethodEncryptionMetadata!.ClearMasterKey();

        // 1. Flip 1 byte of AES-GCM ciphertext in a packed file.
        File.Copy(prePack, packed, overwrite: true);
        var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(input, packed, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);
        var packedBytes = await File.ReadAllBytesAsync(packed);
        var overlayOffset = FindOverlayOffset(packedBytes);
        packedBytes[overlayOffset + NativePacker.OverlayHeader.Size] ^= 0x01;
        await File.WriteAllBytesAsync(packed, packedBytes);

        var (exit1, out1, err1) = RunNative(packed);
        exit1.ShouldNotBe(0);
        out1.ShouldNotContain("SHOULD_NOT_RUN");
        err1.ShouldContain("invalid payload");

        // 2. Re-encrypt a valid AES-GCM overlay whose OJT1 magic is corrupted.
        var badMagicOjt1 = (byte[])validOjt1.Clone();
        badMagicOjt1[0] ^= 0xFF;
        var badMagicExe = Path.Combine(_dir, "Wave11BadOjt1.exe");
        PackRawOverlay(badMagicExe, badMagicOjt1, input, NativePacker.OverlayHeader.FlagRequired | NativePacker.OverlayHeader.FlagJitHook);

        var (exit2, out2, err2) = RunNative(badMagicExe);
        exit2.ShouldNotBe(0);
        out2.ShouldNotContain("SHOULD_NOT_RUN");
        err2.ShouldContain("invalid payload");

        // 3. Re-encrypt a valid AES-GCM overlay whose OJT1 pe_length mismatches.
        var badLenOjt1 = (byte[])validOjt1.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badLenOjt1.AsSpan(12), (uint)(prePackBytes.Length - 1));
        var badLenExe = Path.Combine(_dir, "Wave11BadOjt1Len.exe");
        PackRawOverlay(badLenExe, badLenOjt1, input, NativePacker.OverlayHeader.FlagRequired | NativePacker.OverlayHeader.FlagJitHook);

        var (exit3, out3, err3) = RunNative(badLenExe);
        exit3.ShouldNotBe(0);
        out3.ShouldNotContain("SHOULD_NOT_RUN");
        err3.ShouldContain("invalid payload");

        BinaryPrimitives.ReadUInt32LittleEndian(validOjt1.AsSpan(8)).ShouldBeGreaterThan(0u);

        // 4. Re-encrypt a valid AES-GCM overlay whose OJT1 entry_count exceeds the ECMA-335 24-bit RID cap.
        var badCountOjt1 = (byte[])validOjt1.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badCountOjt1.AsSpan(8), 0x01000000u);
        var badCountExe = Path.Combine(_dir, "Wave11BadOjt1Count.exe");
        PackRawOverlay(badCountExe, badCountOjt1, input, NativePacker.OverlayHeader.FlagRequired | NativePacker.OverlayHeader.FlagJitHook);

        var (exit4, out4, err4) = RunNative(badCountExe);
        exit4.ShouldNotBe(0);
        out4.ShouldNotContain("SHOULD_NOT_RUN");
        err4.ShouldContain("invalid payload");

        // 5. Re-encrypt a valid AES-GCM overlay whose entry 0 has il_size == 0.
        var zeroIlOjt1 = (byte[])validOjt1.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(zeroIlOjt1.AsSpan(NativePacker.JitTableHeader.HeaderSize), 0u);
        var zeroIlExe = Path.Combine(_dir, "Wave11BadOjt1ZeroIl.exe");
        PackRawOverlay(zeroIlExe, zeroIlOjt1, input, NativePacker.OverlayHeader.FlagRequired | NativePacker.OverlayHeader.FlagJitHook);

        var (exit5, out5, err5) = RunNative(zeroIlExe);
        exit5.ShouldNotBe(0);
        out5.ShouldNotContain("SHOULD_NOT_RUN");
        err5.ShouldContain("invalid payload");

        // 6. Re-encrypt a valid AES-GCM overlay whose entry 0 has non-zero flags.
        var badFlagsOjt1 = (byte[])validOjt1.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badFlagsOjt1.AsSpan(NativePacker.JitTableHeader.HeaderSize + 4), 1u);
        var badFlagsExe = Path.Combine(_dir, "Wave11BadOjt1Flags.exe");
        PackRawOverlay(badFlagsExe, badFlagsOjt1, input, NativePacker.OverlayHeader.FlagRequired | NativePacker.OverlayHeader.FlagJitHook);

        var (exit6, out6, err6) = RunNative(badFlagsExe);
        exit6.ShouldNotBe(0);
        out6.ShouldNotContain("SHOULD_NOT_RUN");
        err6.ShouldContain("invalid payload");
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task JitHook_ProcessExit_UncalledEncryptedMethod_CompilesAndRunsCleanly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;
            using System.Runtime.CompilerServices;

            public static class UncalledExitHelper
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public static int Compute(int x) => x * 2;
            }

            public static class Program
            {
                public static int Main()
                {
                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                        Console.WriteLine("EXIT_HOOK:" + UncalledExitHelper.Compute(21));
                    Console.WriteLine("MAIN_DONE");
                    // Under hostfxr_initialize_for_runtime_config component hosting, returning from Main
                    // calls hostfxr_close without coreclr_shutdown; Environment.Exit triggers ProcessExit.
                    Environment.Exit(0);
                    return 0;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave11ProcessExit", source);
        var prePack = Path.Combine(_dir, "Wave11ProcessExit.prepack.exe");
        var packed = Path.Combine(_dir, "Wave11ProcessExit.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var ctx = await processor.LoadAsync(input, settings);
        (await pipeline.ExecuteAsync(ctx)).Success.ShouldBeTrue();
        await processor.SaveAsync(ctx, prePack);

        var origBytes = await File.ReadAllBytesAsync(input);
        var prePackBytes = await File.ReadAllBytesAsync(prePack);
        using (var origMod = ModuleDefMD.Load(origBytes))
        using (var encMod = ModuleDefMD.Load(prePackBytes))
        {
            var origIl = ReadMethodIlBytes(origBytes, origMod, "UncalledExitHelper", "Compute");
            var encIl = ReadMethodIlBytes(prePackBytes, encMod, "UncalledExitHelper", "Compute");
            encIl.ShouldNotBe(origIl);
        }

        File.Copy(prePack, packed);
        NativePacker.Pack(packed, settings, input, ctx.MethodEncryptionMetadata);

        var (exit, stdout, stderr) = RunNative(packed);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain("MAIN_DONE");
        stdout.ShouldContain("EXIT_HOOK:42");
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task JitHook_ClosedSet_ExeUsesJitHook_LibraryFallsBack_AndExecutesCleanly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var csDir = Path.Combine(_dir, "closedset");
        var outDir = Path.Combine(_dir, "closedset-out");
        Directory.CreateDirectory(csDir);

        const string libSource = """
            public static class LibMath
            {
                public static int Scale(int x) => (x * 6) + 6;
            }
            """;
        var libPath = CoreServicesTestSupport.CompileLibrary(csDir, "Wave11CsLib", libSource);

        const string appSource = """
            using System;
            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("CS_VAL=" + LibMath.Scale(6));
                    return 0;
                }
            }
            """;
        var appPath = CoreServicesTestSupport.CompileExe(csDir, "Wave11CsApp", appSource, libPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateClosedSetAsync(
            [
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() }
            ],
            outDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ModuleResults
            .SelectMany(r => r.Warnings)
            .ShouldContain(w => w.Contains("requires an executable entry point", StringComparison.OrdinalIgnoreCase));

        var outExe = Path.Combine(outDir, "Wave11CsApp.exe");
        var outLib = Path.Combine(outDir, "Wave11CsLib.dll");
        NativePacker.LooksLikePackedHost(outExe).ShouldBeTrue();

        var packedBytes = await File.ReadAllBytesAsync(outExe);
        var overlayOffset = FindOverlayOffset(packedBytes);
        overlayOffset.ShouldBeGreaterThanOrEqualTo(0);
        var header = packedBytes.AsSpan(overlayOffset, NativePacker.OverlayHeader.Size);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.FlagsOffset..]);
        (flags & NativePacker.OverlayHeader.FlagJitHook).ShouldBe(NativePacker.OverlayHeader.FlagJitHook);

        // Decrypt the packed EXE's overlay to verify the actual pre-pack PE uses OJT1 and has no <MethodCrypt>.
        var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.PayloadLengthOffset..]);
        var bindingHash = NativePacker.ComputeHostBindingHash(packedBytes.AsSpan(0, overlayOffset));
        var overlayKey = NativePacker.ReconstructKey(header, bindingHash);
        var plainOverlay = new byte[payloadLen];
        using (var aes = new AesGcm(overlayKey, NativePacker.OverlayHeader.TagSize))
        {
            aes.Decrypt(
                header.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize),
                packedBytes.AsSpan(overlayOffset + NativePacker.OverlayHeader.Size, payloadLen),
                header.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize),
                plainOverlay,
                header[..NativePacker.OverlayHeader.AadSize]);
        }
        BinaryPrimitives.ReadUInt32LittleEndian(plainOverlay.AsSpan(0)).ShouldBe(NativePacker.JitTableHeader.Magic);
        var ojtEntryCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(plainOverlay.AsSpan(8));
        var prePackOffset = NativePacker.JitTableHeader.HeaderSize + ojtEntryCount * NativePacker.JitTableHeader.EntrySize;
        var prePackExeBytes = plainOverlay.AsSpan(prePackOffset).ToArray();
        prePackExeBytes.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);
        using (var appMod = ModuleDefMD.Load(prePackExeBytes))
            appMod.Types.Any(t => t.FullName == "Obfy.Runtime.<MethodCrypt>").ShouldBeFalse();

        // Library assembly fell back to managed MethodEncryption (<MethodCrypt> present with randomized per-build magic).
        var outLibBytes = await File.ReadAllBytesAsync(outLib);
        outLibBytes.AsSpan().IndexOf(MethodEncryptionMetadata.Magic).ShouldBe(-1);
        using (var libMod = ModuleDefMD.Load(outLibBytes))
        {
            var crypt = libMod.Types.Single(t => t.FullName == "Obfy.Runtime.<MethodCrypt>");
            var blobField = crypt.FindField("_blob").ShouldNotBeNull();
            blobField.HasFieldRVA.ShouldBeTrue();
            var blobAt = (int)libMod.Metadata.PEImage.ToFileOffset(blobField.RVA);
            BinaryPrimitives.ReadInt32LittleEndian(outLibBytes.AsSpan(blobAt + MethodEncryptionMetadata.FormatVersionOffset))
                .ShouldBe(MethodEncryptionMetadata.FormatVersion);
        }

        var (exit, stdout, stderr) = RunNative(outExe);
        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain("CS_VAL=42");
    }

    [Theory]
    [Trait("Category", "WindowsOnly")]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task JitHook_LiveE2E_AcrossNet8Net9Net10_TieredPgo_LargeHeap_EH_Duplicate_Concurrency_AndCiphertextPersistence(int major)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tfmDir = Path.Combine(_dir, $"net{major}");
        Directory.CreateDirectory(tfmDir);

        var probeSource = BuildLiveProbeSource();
        var input = CompileExeForMajor(tfmDir, $"Wave11ProbeNet{major}", major, probeSource);
        var prePack = Path.Combine(tfmDir, $"Wave11ProbeNet{major}.prepack.exe");
        var packed = Path.Combine(tfmDir, $"Wave11ProbeNet{major}.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var ctx = await processor.LoadAsync(input, settings);
        var pipeRes = await pipeline.ExecuteAsync(ctx);
        pipeRes.Success.ShouldBeTrue(pipeRes.ErrorMessage);
        ctx.MethodEncryptionMetadata.ShouldNotBeNull();
        ctx.MethodEncryptionMetadata!.IsJitHook.ShouldBeTrue();
        await processor.SaveAsync(ctx, prePack);

        var origBytes = await File.ReadAllBytesAsync(input);
        var prePackBytes = await File.ReadAllBytesAsync(prePack);

        byte[] origSmall, encSmall, origUncalled, encUncalled, origLarge, encLarge;
        using (var origMod = ModuleDefMD.Load(origBytes))
        using (var encMod = ModuleDefMD.Load(prePackBytes))
        {
            origSmall = ReadMethodIlBytes(origBytes, origMod, "ProbeTargets", "SmallHot");
            encSmall = ReadMethodIlBytes(prePackBytes, encMod, "ProbeTargets", "SmallHot");
            origUncalled = ReadMethodIlBytes(origBytes, origMod, "ProbeTargets", "Uncalled");
            encUncalled = ReadMethodIlBytes(prePackBytes, encMod, "ProbeTargets", "Uncalled");
            origLarge = ReadMethodIlBytes(origBytes, origMod, "ProbeTargets", "LargeHot");
            encLarge = ReadMethodIlBytes(prePackBytes, encMod, "ProbeTargets", "LargeHot");
        }

        encSmall.Length.ShouldBeLessThanOrEqualTo(512);
        encLarge.Length.ShouldBeGreaterThan(512);
        encSmall.ShouldNotBe(origSmall);
        encUncalled.ShouldNotBe(origUncalled);
        encLarge.ShouldNotBe(origLarge);

        File.Copy(prePack, packed);
        NativePacker.Pack(packed, settings, input, ctx.MethodEncryptionMetadata);

        var args = $"{Convert.ToHexString(encSmall)} {Convert.ToHexString(encUncalled)} {Convert.ToHexString(encLarge)}";
        var (exit, stdout, stderr) = RunNative(packed, args, new Dictionary<string, string?>
        {
            ["DOTNET_TieredCompilation"] = "1",
            ["DOTNET_TieredPGO"] = "1",
            ["DOTNET_AltJit"] = "*",
            ["COMPlus_AltJit"] = "*",
            ["DOTNET_AltJitName"] = "fake_altjit.dll",
            ["COMPlus_AltJitName"] = "fake_altjit.dll",
            ["DOTNET_JitName"] = "fake_jit.dll",
            ["COMPlus_JitName"] = "fake_jit.dll"
        });

        exit.ShouldBe(0, $"net{major} failed.\nstdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain($"RUNTIME_MAJOR={major}");
        stdout.ShouldContain("SMALL_IL_STILL_ENCRYPTED=True");
        stdout.ShouldContain("UNCALLED_IL_STILL_ENCRYPTED=True");
        stdout.ShouldContain("LARGE_IL_STILL_ENCRYPTED=True");
        stdout.ShouldContain("ENV_STRIPPED=True");
        stdout.ShouldContain("ALL_CHECKS_PASSED=True");
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task JitHook_CombinedProtections_AndEnvStripping_ExecutesCleanly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            public static class SecretService
            {
                public static int Calculate(int a, int b)
                {
                    var total = a * 17 + b * 5;
                    for (var i = 0; i < 10; i++)
                    {
                        if ((i & 1) == 0)
                            total += i * 3;
                        else
                            total ^= (i + 11);
                    }
                    return total;
                }

                public static string Banner() => "OBFY-WAVE11-JITHOOK-COMBINED-BANNER-9914";
            }

            public static class Program
            {
                public static int Main()
                {
                    var envClean =
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_AltJit")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPlus_AltJit")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_JitName")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPlus_JitName")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_AltJitName")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPlus_AltJitName"));
                    Console.WriteLine("VAL=" + SecretService.Calculate(4, 9));
                    Console.WriteLine("BANNER=" + SecretService.Banner());
                    Console.WriteLine("ENV_CLEAN=" + envClean);
                    return envClean ? 0 : 2;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "Wave11ComboApp", source);
        var packed = Path.Combine(_dir, "Wave11ComboApp.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiMetadataAnalysis = true;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Aes256;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Combined;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(input, packed, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsEncrypted.ShouldBeGreaterThan(0);
        result.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);

        var expectedTotal = 4 * 17 + 9 * 5;
        for (var i = 0; i < 10; i++)
            expectedTotal = (i & 1) == 0 ? expectedTotal + i * 3 : expectedTotal ^ (i + 11);

        var (exit, stdout, stderr) = RunNative(packed, env: new Dictionary<string, string?>
        {
            ["DOTNET_AltJit"] = "*",
            ["COMPlus_AltJit"] = "*",
            ["DOTNET_JitName"] = "fake.dll",
            ["COMPlus_JitName"] = "fake.dll",
            ["DOTNET_AltJitName"] = "fake_alt.dll",
            ["COMPlus_AltJitName"] = "fake_alt.dll"
        });

        exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain($"VAL={expectedTotal}");
        stdout.ShouldContain("BANNER=OBFY-WAVE11-JITHOOK-COMBINED-BANNER-9914");
        stdout.ShouldContain("ENV_CLEAN=True");
    }

    #region Helpers

    private static string BuildLiveProbeSource()
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            using System;
            using System.Linq;
            using System.Reflection;
            using System.Threading;
            using System.Threading.Tasks;

            public static class ProbeTargets
            {
                public static int SmallHot(int x)
                {
                    var y = (x * 13) ^ 0x5A;
                    if ((x & 3) == 0) y += 19;
                    else y -= 7;
                    return y;
                }

                public static int Uncalled(int x)
                {
                    return (x * 97) + 12345;
                }

                public static int DuplicateA(int x) => (x * 31) + 17;
                public static int DuplicateB(int x) => (x * 31) + 17;

                public static int EhTarget(int x, out bool finallyRan)
                {
                    finallyRan = false;
                    var result = 0;
                    try
                    {
                        if (x < 0) throw new InvalidOperationException("neg");
                        result = x * 5 + 2;
                    }
                    catch (InvalidOperationException)
                    {
                        result = -x * 3;
                    }
                    finally
                    {
                        finallyRan = true;
                    }
                    return result;
                }

                public static int LargeHot(int seed)
                {
                    var acc = seed;
            """);
        for (var i = 0; i < 65; i++)
        {
            sb.AppendLine($"        acc = ((acc + {i * 3 + 1}) ^ {(i * 17 + 5) & 0xFF}) + ((acc & 7) == {i & 7} ? {i + 2} : {i + 1});");
        }
        sb.AppendLine("""
                    return acc;
                }

                public static int Par0(int x) => x * 2 + 1;
                public static int Par1(int x) => x * 3 + 2;
                public static int Par2(int x) => x * 4 + 3;
                public static int Par3(int x) => x * 5 + 4;
                public static int Par4(int x) => x * 6 + 5;
                public static int Par5(int x) => x * 7 + 6;
                public static int Par6(int x) => x * 8 + 7;
                public static int Par7(int x) => x * 9 + 8;
            }

            public static class Program
            {
                public static int Main(string[] args)
                {
                    Console.WriteLine("RUNTIME_MAJOR=" + Environment.Version.Major);
                    var expectedSmall = Convert.FromHexString(args[0]);
                    var expectedUncalled = Convert.FromHexString(args[1]);
                    var expectedLarge = Convert.FromHexString(args[2]);

                    // Hot loops trigger Tier-0 -> Tier-1 / Dynamic PGO recompilation.
                    var smallSum = 0;
                    var largeSum = 0;
                    for (var i = 0; i < 15000; i++)
                    {
                        smallSum = unchecked(smallSum + ProbeTargets.SmallHot(i));
                        largeSum = unchecked(largeSum + ProbeTargets.LargeHot(i & 31));
                    }
                    var refSmallSum = 0;
                    var refLargeSum = 0;
                    for (var i = 0; i < 15000; i++)
                    {
                        var y = (i * 13) ^ 0x5A;
                        y = (i & 3) == 0 ? y + 19 : y - 7;
                        refSmallSum = unchecked(refSmallSum + y);

                        var acc = i & 31;
            """);
        for (var i = 0; i < 65; i++)
        {
            sb.AppendLine($"            acc = ((acc + {i * 3 + 1}) ^ {(i * 17 + 5) & 0xFF}) + ((acc & 7) == {i & 7} ? {i + 2} : {i + 1});");
        }
        sb.AppendLine("""
                        refLargeSum = unchecked(refLargeSum + acc);
                    }
                    if (smallSum != refSmallSum || largeSum != refLargeSum)
                        return 10;

                    // Duplicate IL bodies with distinct nonces/hashes.
                    if (ProbeTargets.DuplicateA(10) != 327 || ProbeTargets.DuplicateB(10) != 327)
                        return 11;

                    // EH clauses (normal + catch + finally).
                    var ehOk = ProbeTargets.EhTarget(6, out var f1);
                    var ehThrow = ProbeTargets.EhTarget(-4, out var f2);
                    if (ehOk != 32 || !f1 || ehThrow != 12 || !f2)
                        return 12;

                    // Concurrent first-time JIT compilation of 8 distinct uncompiled encrypted methods.
                    using var barrier = new Barrier(8);
                    var parResults = new int[8];
                    Parallel.For(0, 8, idx =>
                    {
                        barrier.SignalAndWait();
                        parResults[idx] = idx switch
                        {
                            0 => ProbeTargets.Par0(10),
                            1 => ProbeTargets.Par1(10),
                            2 => ProbeTargets.Par2(10),
                            3 => ProbeTargets.Par3(10),
                            4 => ProbeTargets.Par4(10),
                            5 => ProbeTargets.Par5(10),
                            6 => ProbeTargets.Par6(10),
                            _ => ProbeTargets.Par7(10),
                        };
                    });
                    for (var idx = 0; idx < 8; idx++)
                    {
                        if (parResults[idx] != 10 * (idx + 2) + (idx + 1))
                            return 13;
                    }

                    // Core OBF-040 security invariant: in-memory IL MUST remain encrypted ciphertext
                    // both for uncalled methods AND for already JIT-compiled/recompiled methods!
                    var actualSmall = typeof(ProbeTargets).GetMethod("SmallHot")!.GetMethodBody()!.GetILAsByteArray()!;
                    var actualUncalled = typeof(ProbeTargets).GetMethod("Uncalled")!.GetMethodBody()!.GetILAsByteArray()!;
                    var actualLarge = typeof(ProbeTargets).GetMethod("LargeHot")!.GetMethodBody()!.GetILAsByteArray()!;
                    var smallStillEnc = actualSmall.SequenceEqual(expectedSmall);
                    var uncalledStillEnc = actualUncalled.SequenceEqual(expectedUncalled);
                    var largeStillEnc = actualLarge.SequenceEqual(expectedLarge);

                    var envStripped =
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_AltJit")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPlus_AltJit")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_AltJitName")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPlus_AltJitName")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_JitName")) &&
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPlus_JitName"));

                    Console.WriteLine("SMALL_IL_STILL_ENCRYPTED=" + smallStillEnc);
                    Console.WriteLine("UNCALLED_IL_STILL_ENCRYPTED=" + uncalledStillEnc);
                    Console.WriteLine("LARGE_IL_STILL_ENCRYPTED=" + largeStillEnc);
                    Console.WriteLine("ENV_STRIPPED=" + envStripped);
                    var passed = smallStillEnc && uncalledStillEnc && largeStillEnc && envStripped;
                    Console.WriteLine("ALL_CHECKS_PASSED=" + passed);
                    return passed ? 0 : 14;
                }
            }
            """);
        return sb.ToString();
    }

    private static string CompileExeForMajor(string dir, string assemblyName, int major, string source)
    {
        var refPackRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "dotnet", "packs", "Microsoft.NETCore.App.Ref");
        var packDir = Directory.GetDirectories(refPackRoot, $"{major}.*")
            .Select(d => new { Path = d, Ver = Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0) })
            .OrderByDescending(x => x.Ver)
            .First()
            .Path;
        var refsDir = Path.Combine(packDir, "ref", $"net{major}.0");
        var refs = Directory.GetFiles(refsDir, "*.dll")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();

        var tfmAttr = $"[assembly: System.Runtime.Versioning.TargetFramework(\".NETCoreApp,Version=v{major}.0\", FrameworkDisplayName = \".NET {major}.0\")]";
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(tfmAttr), CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release, nullableContextOptions: NullableContextOptions.Enable));

        var exePath = Path.Combine(dir, assemblyName + ".exe");
        var emit = compilation.Emit(exePath);
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        var rcJson = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{major}}.0",
                "rollForward": "LatestMinor",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{major}}.0.0"
                }
              }
            }
            """;
        File.WriteAllText(Path.ChangeExtension(exePath, ".runtimeconfig.json"), rcJson);
        return exePath;
    }

    private static byte[] ReadMethodIlBytes(byte[] pe, ModuleDefMD module, string typeName, string methodName)
    {
        var method = module.Types.Single(t => t.Name == typeName).FindMethod(methodName)!;
        var fileOffset = MethodBodyPeEncryptor.RvaToOffset(pe, (uint)method.RVA);
        fileOffset.ShouldBeGreaterThanOrEqualTo(0);
        MethodBodyPeEncryptor.TryReadMethodBodyLayout(pe, fileOffset, out var headerSize, out var ilSize).ShouldBeTrue();
        return pe.AsSpan(fileOffset + headerSize, ilSize).ToArray();
    }

    private static void PackRawOverlay(string outputExe, byte[] overlayPlaintext, string runtimeConfigSourcePath, uint flags)
    {
        var stub = LoadEmbeddedNativeHost();
        var sentinelAt = stub.AsSpan().IndexOf(NativePacker.Sentinel);
        sentinelAt.ShouldBeGreaterThanOrEqualTo(0);
        BinaryPrimitives.WriteUInt64LittleEndian(stub.AsSpan(sentinelAt), (ulong)stub.Length);
        using (var pe = new PEReader(new MemoryStream(stub, writable: false)))
        {
            var subsystemOffset = pe.PEHeaders.PEHeaderStartOffset + 68;
            BinaryPrimitives.WriteUInt16LittleEndian(stub.AsSpan(subsystemOffset), (ushort)Subsystem.WindowsCui);
        }

        var rcBytes = Encoding.UTF8.GetBytes(NativePacker.BuildRuntimeConfig(8, runtimeConfigSourcePath));
        var rcSha = SHA256.HashData(rcBytes);
        var bindingHash = NativePacker.ComputeHostBindingHash(stub);
        var key = RandomNumberGenerator.GetBytes(NativePacker.OverlayHeader.KeySize);
        var nonce = RandomNumberGenerator.GetBytes(NativePacker.OverlayHeader.NonceSize);
        var shareA = RandomNumberGenerator.GetBytes(NativePacker.OverlayHeader.KeySize);
        var shareB = new byte[NativePacker.OverlayHeader.KeySize];
        for (var i = 0; i < shareB.Length; i++)
            shareB[i] = (byte)(key[i] ^ shareA[i] ^ nonce[i % nonce.Length] ^ bindingHash[i]);

        var cipher = new byte[overlayPlaintext.Length];
        var header = NativePacker.BuildHeader((uint)cipher.Length, nonce, shareA, shareB, 8, rcSha, flags);
        using (var aes = new AesGcm(key, NativePacker.OverlayHeader.TagSize))
        {
            aes.Encrypt(nonce, overlayPlaintext, cipher,
                header.AsSpan(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize),
                header.AsSpan(0, NativePacker.OverlayHeader.AadSize));
        }

        using (var fs = File.Create(outputExe))
        {
            fs.Write(stub);
            fs.Write(header);
            fs.Write(cipher);
        }
        File.WriteAllBytes(NativePacker.RuntimeConfigPathFor(outputExe), rcBytes);
    }

    private static byte[] LoadEmbeddedNativeHost()
    {
        using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(NativePacker.EmbeddedName);
        stream.ShouldNotBeNull();
        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        return ms.ToArray();
    }

    private static int FindOverlayOffset(byte[] packed)
    {
        var magic = NativePacker.Magic;
        for (var i = 0; i <= packed.Length - NativePacker.OverlayHeader.Size; i++)
        {
            if (packed.AsSpan(i, magic.Length).SequenceEqual(magic) &&
                NativePacker.IsValidHeader(packed.AsSpan(i, NativePacker.OverlayHeader.Size), i, packed.Length))
            {
                return i;
            }
        }
        return -1;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunNative(
        string exePath,
        string args = "",
        IReadOnlyDictionary<string, string?>? env = null)
    {
        var psi = new ProcessStartInfo(exePath, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
        };
        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                if (v is null) psi.Environment.Remove(k);
                else psi.Environment[k] = v;
            }
        }

        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(60_000).ShouldBeTrue($"Process timed out: {exePath}");
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }

    #endregion
}
