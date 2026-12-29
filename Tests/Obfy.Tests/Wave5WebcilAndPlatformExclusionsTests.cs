using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Xml.Linq;
using Autofac;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public sealed class Wave5WebcilAndPlatformExclusionsTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave5a");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region Webcil Container Round-Trip & Pipeline Integration

    [Theory]
    [InlineData((ushort)0, 0u)]
    [InlineData((ushort)1, 0x00102030u)]
    public void WebcilContainer_WrapAndTryUnwrap_RoundTripsV0AndV1_AndExecutesIdentically(
        ushort versionMajor, uint tableBase)
    {
        const string source = """
            namespace WebcilSample;

            public static class Calculator
            {
                public static int Combine(int a, int b)
                {
                    int acc = a * 7;
                    for (int i = 0; i < 4; i++)
                        acc += b ^ i;
                    return acc;
                }

                public static string Greeting() => "hello-from-webcil";
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, $"WebcilV{versionMajor}", source);
        var originalPe = File.ReadAllBytes(dllPath);

        var wrapMeta = versionMajor == 0
            ? null
            : new WebcilMetadata { VersionMajor = 1, VersionMinor = 0, TableBase = tableBase };
        var wasmBytes = WebcilContainer.Wrap(originalPe, wrapMeta);

        WebcilContainer.HasWasmMagic(wasmBytes).ShouldBeTrue();
        WebcilContainer.IsWebcilWasm(wasmBytes).ShouldBeTrue();

        WebcilContainer.TryUnwrap(wasmBytes, out var unwrappedPe, out var metadata).ShouldBeTrue();
        metadata.VersionMajor.ShouldBe(versionMajor);
        metadata.TableBase.ShouldBe(tableBase);
        metadata.IsActiveDataSegment.ShouldBeFalse();

        using (var module = ModuleDefMD.Load(unwrappedPe))
        {
            module.Types.ShouldContain(t => t.FullName == "WebcilSample.Calculator");
        }

        var (combined, greeting) = WithLoadedStream(unwrappedPe, asm =>
        {
            var t = asm.GetType("WebcilSample.Calculator")!;
            var c = (int)t.GetMethod("Combine")!.Invoke(null, [5, 3])!;
            var g = (string)t.GetMethod("Greeting")!.Invoke(null, null)!;
            return (c, g);
        });

        combined.ShouldBe(5 * 7 + (3 ^ 0) + (3 ^ 1) + (3 ^ 2) + (3 ^ 3));
        greeting.ShouldBe("hello-from-webcil");
    }

    [Fact]
    public void WebcilContainer_ActiveDataSegmentWrapper_UpdatesMemoryPagesAndWebcilSizeOnRewrap()
    {
        const string smallSource = """
            public static class SmallProbe
            {
                public static int Value() => 123;
            }
            """;

        var smallDll = CoreServicesTestSupport.CompileLibrary(_dir, "SmallActiveWebcil", smallSource);
        var smallPe = File.ReadAllBytes(smallDll);

        // Extract raw WbIL payload from a default wrap and build a synthetic active-segment WASM wrapper
        // with a Memory section (initial=1 page), Export("webcilSize"), Global(i32.const), and Data(i32.const 1024).
        var passiveWasm = WebcilContainer.Wrap(smallPe);
        var smallWebcil = ExtractWebcilPayloadFromPassiveWasm(passiveWasm);

        const uint activeOffset = 1024;
        var activeWasm = BuildSyntheticActiveWebcilWasm(smallWebcil, activeOffset, initialPages: 1);

        WebcilContainer.IsWebcilWasm(activeWasm).ShouldBeTrue();
        WebcilContainer.TryUnwrap(activeWasm, out var unwrappedSmallPe, out var meta).ShouldBeTrue();
        meta.IsActiveDataSegment.ShouldBeTrue();
        meta.DataOffset.ShouldBe(activeOffset);
        meta.InitialMemoryPages.ShouldBe(1u);

        using (var mod = ModuleDefMD.Load(unwrappedSmallPe))
            mod.Types.ShouldContain(t => t.Name == "SmallProbe");

        // Now compile a larger (>70 KB) assembly so re-wrapping must grow Memory pages from 1 -> >= 2.
        var bigString = new string('W', 72 * 1024);
        var largeSource = $$"""
            public static class LargeProbe
            {
                public static int Length() => "{{bigString}}".Length;
            }
            """;
        var largeDll = CoreServicesTestSupport.CompileLibrary(_dir, "LargeActiveWebcil", largeSource);
        var largePe = File.ReadAllBytes(largeDll);

        var rewrappedWasm = WebcilContainer.Wrap(largePe, meta);
        WebcilContainer.IsWebcilWasm(rewrappedWasm).ShouldBeTrue();
        WebcilContainer.TryUnwrap(rewrappedWasm, out var unwrappedLargePe, out var rewrappedMeta).ShouldBeTrue();

        rewrappedMeta.IsActiveDataSegment.ShouldBeTrue();
        rewrappedMeta.DataOffset.ShouldBe(activeOffset);
        rewrappedMeta.InitialMemoryPages.ShouldBeGreaterThanOrEqualTo(2u);
        var rewrappedPayload = ExtractWebcilPayloadFromActiveWasm(rewrappedWasm);
        ReadSingleI32Global(rewrappedWasm).ShouldBe(rewrappedPayload.Length);

        WithLoadedStream(unwrappedLargePe, asm =>
        {
            var t = asm.GetType("LargeProbe")!;
            return (int)t.GetMethod("Length")!.Invoke(null, null)!;
        }).ShouldBe(72 * 1024);
    }

    [Fact]
    public async Task ObfuscationService_ObfuscatesWebcilWasmWithBlazorWasmProfile_AndExecutesIdentically()
    {
        const string source = """
            namespace BlazorApp;

            public static class PublicHarness
            {
                public static string Execute(int input) =>
                    $"{SecretVault.Reveal<int>()}:{SecretVault.Compute(input)}";
            }

            internal static class SecretVault
            {
                internal static string Reveal<T>()
                {
                    System.Span<int> guard = stackalloc int[1];
                    guard[0] = 1;
                    return guard[0] > 0 ? "blazor-webcil-secret-token" : "";
                }

                internal static int Compute(int n)
                {
                    int result = 17;
                    for (int i = 1; i <= n; i++)
                        result = (result * 3) ^ i;
                    return result;
                }
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "BlazorTarget", source);
        var inputWasmPath = Path.Combine(_dir, "BlazorTarget.wasm");
        var outputWasmPath = Path.Combine(_dir, "BlazorTarget.obf.wasm");

        var initialWasm = WebcilContainer.Wrap(File.ReadAllBytes(dllPath));
        await File.WriteAllBytesAsync(inputWasmPath, initialWasm);

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = RuntimeProfile.BlazorWasm;
        settings.StringEncryption.Enabled = true;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Intensity = 60;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.Virtualization.Enabled = true;
        settings.Exclusions.Types.Add("PublicHarness");

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputWasmPath, outputWasmPath, settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBeGreaterThan(0);
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);
        result.SymbolMap.Keys.ShouldContain(k => k.StartsWith("Type:Obfy.Runtime.Vm", StringComparison.Ordinal));
        File.Exists(outputWasmPath).ShouldBeTrue();

        var outputWasmBytes = await File.ReadAllBytesAsync(outputWasmPath);
        WebcilContainer.IsWebcilWasm(outputWasmBytes).ShouldBeTrue();
        WebcilContainer.TryUnwrap(outputWasmBytes, out var obfPeBytes, out _).ShouldBeTrue();

        using (var obfModule = ModuleDefMD.Load(obfPeBytes))
        {
            obfModule.Types.ShouldContain(t => t.Name == "PublicHarness");
            obfModule.Types.ShouldNotContain(t => t.Name == "SecretVault");

            var allStrings = string.Join("\n", obfModule.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as string)
                .Where(s => s is not null));
            allStrings.ShouldNotContain("blazor-webcil-secret-token");
        }

        var expected = WithLoadedStream(File.ReadAllBytes(dllPath), asm =>
            (string)asm.GetType("BlazorApp.PublicHarness")!.GetMethod("Execute")!.Invoke(null, [6])!);
        var actual = WithLoadedStream(obfPeBytes, asm =>
            (string)asm.GetType("BlazorApp.PublicHarness")!.GetMethod("Execute")!.Invoke(null, [6])!);

        actual.ShouldBe(expected);
    }

    [Fact]
    public async Task ObfuscationService_RejectsNonWebcilWasm_WithClearErrorMessage()
    {
        // Valid WebAssembly module containing no WbIL payload
        byte[] plainWasm =
        [
            0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
            0x01, 0x04, 0x01, 0x60, 0x00, 0x00, // Type: () -> ()
            0x03, 0x02, 0x01, 0x00,             // Func 0: type 0
            0x0A, 0x04, 0x01, 0x02, 0x00, 0x0B  // Code: empty body
        ];
        WebcilContainer.HasWasmMagic(plainWasm).ShouldBeTrue();
        WebcilContainer.IsWebcilWasm(plainWasm).ShouldBeFalse();

        var inputPath = Path.Combine(_dir, "native.wasm");
        var outputPath = Path.Combine(_dir, "native.obf.wasm");
        await File.WriteAllBytesAsync(inputPath, plainWasm);

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = RuntimeProfile.BlazorWasm;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("not a .NET Webcil container", Case.Insensitive);
        File.Exists(outputPath).ShouldBeFalse();
    }

    [Fact]
    public void ObfuscationTarget_And_GenerateOutputPath_SupportWasmFiles()
    {
        var wasmTarget = ObfuscationTarget.ForFile(Path.Combine(_dir, "Sample.wasm"), null, isDirectory: false);
        wasmTarget.TargetType.ShouldBe(TargetType.Assembly);

        ObfuscationService.GenerateOutputPath(Path.Combine(_dir, "Sample.wasm"))
            .ShouldBe(Path.Combine(_dir, "Sample.obfuscated.wasm"));
    }

    [Fact]
    public async Task ObfuscationService_WebcilWasmWithDefaultProfile_GatesPeOnlyPassesWithWarning_AndExecutesIdentically()
    {
        const string source = """
            namespace BlazorDefaultFallback;

            public static class PublicApi
            {
                public static string Run(int x) => SecretCalc.Compute(x) + ":" + SecretCalc.Token();
            }

            internal static class SecretCalc
            {
                internal static string Token() => "default-profile-webcil-secret";
                internal static int Compute(int n)
                {
                    int acc = 11;
                    for (int i = 0; i < n; i++)
                        acc = (acc * 5) ^ (i + 3);
                    return acc;
                }
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "WebcilDefaultGating", source);
        var inputWasm = Path.Combine(_dir, "WebcilDefaultGating.wasm");
        var outputWasm = Path.Combine(_dir, "WebcilDefaultGating.obf.wasm");
        await File.WriteAllBytesAsync(inputWasm, WebcilContainer.Wrap(File.ReadAllBytes(dllPath)));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.Default,
            StringEncryption = { Enabled = true },
            ControlFlow = { Enabled = true, Intensity = 60 },
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Protection =
            {
                MethodEncryption = true,
                AntiDump = true,
                AntiDebug = true,
                AntiTamper = { Enabled = true }
            },
            DependencyEmbedding = { Enabled = true },
            Packing = { Enabled = true },
            Exclusions = { Types = ["PublicApi"] }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputWasm, outputWasm, settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.PackedLauncherPath.ShouldBeNull();
        result.Warnings.ShouldContain(w =>
            w.Contains("Webcil (.wasm)", StringComparison.OrdinalIgnoreCase) &&
            w.Contains("MethodEncryption", StringComparison.OrdinalIgnoreCase) &&
            w.Contains("AntiTamper", StringComparison.OrdinalIgnoreCase) &&
            w.Contains("AntiDump", StringComparison.OrdinalIgnoreCase) &&
            w.Contains("DependencyEmbedding", StringComparison.OrdinalIgnoreCase) &&
            w.Contains("Packing", StringComparison.OrdinalIgnoreCase));

        // Caller's original settings object must remain untouched
        settings.RuntimeProfile.ShouldBe(RuntimeProfile.Default);
        settings.Protection.MethodEncryption.ShouldBeTrue();
        settings.Protection.AntiTamper.Enabled.ShouldBeTrue();
        settings.Packing.Enabled.ShouldBeTrue();

        var outWasmBytes = await File.ReadAllBytesAsync(outputWasm);
        WebcilContainer.IsWebcilWasm(outWasmBytes).ShouldBeTrue();
        WebcilContainer.TryUnwrap(outWasmBytes, out var obfPe, out _).ShouldBeTrue();

        using (var obfModule = ModuleDefMD.Load(obfPe))
        {
            obfModule.Types.ShouldNotContain(t => t.FullName.Contains("<MethodCrypt>", StringComparison.Ordinal));
            obfModule.Types.ShouldNotContain(t => t.FullName.Contains("<AntiTamper>", StringComparison.Ordinal));
            obfModule.Types.ShouldNotContain(t => t.FullName.Contains("<AntiDump>", StringComparison.Ordinal));
            obfModule.Types.ShouldNotContain(t => t.FullName.Contains("SecretCalc", StringComparison.Ordinal));
        }

        var expected = WithLoadedStream(File.ReadAllBytes(dllPath), asm =>
            (string)asm.GetType("BlazorDefaultFallback.PublicApi")!.GetMethod("Run")!.Invoke(null, [5])!);
        var actual = WithLoadedStream(obfPe, asm =>
            (string)asm.GetType("BlazorDefaultFallback.PublicApi")!.GetMethod("Run")!.Invoke(null, [5])!);
        actual.ShouldBe(expected);
    }

    [Fact]
    public async Task ClosedSetProcessor_WebcilWasmWithDefaultProfile_GatesPeOnlyPassesWithWarning_AndExecutesIdentically()
    {
        const string libSource = """
            namespace BlazorSetLib;

            public static class LibApi
            {
                public static string GetSecret() => "closed-set-webcil-secret";
            }
            """;
        const string appSource = """
            namespace BlazorSetApp;

            public static class AppEntry
            {
                public static string Run() => BlazorSetLib.LibApi.GetSecret();
            }
            """;

        var libDll = CoreServicesTestSupport.CompileLibrary(_dir, "BlazorSetLib", libSource);
        var appDll = CoreServicesTestSupport.CompileLibrary(_dir, "BlazorSetApp", appSource, libDll);

        var libWasm = Path.Combine(_dir, "BlazorSetLib.wasm");
        var appWasm = Path.Combine(_dir, "BlazorSetApp.wasm");
        await File.WriteAllBytesAsync(libWasm, WebcilContainer.Wrap(File.ReadAllBytes(libDll)));
        await File.WriteAllBytesAsync(appWasm, WebcilContainer.Wrap(File.ReadAllBytes(appDll)));

        var outDir = Path.Combine(_dir, "closed-webcil-out");
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.Default,
            StringEncryption = { Enabled = true },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Protection = { MethodEncryption = true, AntiDump = true, AntiTamper = { Enabled = true } },
            DependencyEmbedding = { Enabled = true },
            Packing = { Enabled = true },
            Exclusions = { Types = ["AppEntry"] }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var closed = await container.Resolve<IObfuscationService>().ObfuscateClosedSetAsync(
            [ClosedSetInput.From(libWasm), ClosedSetInput.From(appWasm)],
            outDir,
            settings);

        closed.Success.ShouldBeTrue(closed.ErrorMessage);
        closed.ModuleResults.Count.ShouldBe(2);
        foreach (var mr in closed.ModuleResults)
        {
            mr.Warnings.ShouldContain(w => w.Contains("Webcil (.wasm)", StringComparison.OrdinalIgnoreCase));
        }

        var outLibBytes = await File.ReadAllBytesAsync(Path.Combine(outDir, "BlazorSetLib.wasm"));
        var outAppBytes = await File.ReadAllBytesAsync(Path.Combine(outDir, "BlazorSetApp.wasm"));
        WebcilContainer.TryUnwrap(outLibBytes, out var outLibPe, out _).ShouldBeTrue();
        WebcilContainer.TryUnwrap(outAppBytes, out var outAppPe, out _).ShouldBeTrue();

        var alc = new AssemblyLoadContext($"w5-set-wasm-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var msLib = new MemoryStream(outLibPe);
            using var msApp = new MemoryStream(outAppPe);
            alc.LoadFromStream(msLib);
            var appAsm = alc.LoadFromStream(msApp);
            appAsm.GetType("BlazorSetApp.AppEntry")!.GetMethod("Run")!.Invoke(null, null)
                .ShouldBe("closed-set-webcil-secret");
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task MergeAndObfuscateAsync_RejectsWasmInputs_WithClearErrorMessage()
    {
        const string source = "public static class MergeProbe { public static int X() => 1; }";
        var dll = CoreServicesTestSupport.CompileLibrary(_dir, "MergeWasmProbe", source);
        var wasm1 = Path.Combine(_dir, "Part1.wasm");
        var wasm2 = Path.Combine(_dir, "Part2.wasm");
        await File.WriteAllBytesAsync(wasm1, WebcilContainer.Wrap(File.ReadAllBytes(dll)));
        await File.WriteAllBytesAsync(wasm2, WebcilContainer.Wrap(File.ReadAllBytes(dll)));

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().MergeAndObfuscateAsync(
            [wasm1, wasm2],
            Path.Combine(_dir, "Merged.dll"),
            new ObfySettings());

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("ILRepack", Case.Insensitive);
        result.ErrorMessage.ShouldContain(".wasm", Case.Insensitive);
    }

    [Fact]
    public void WebcilContainer_ImportedGlobalBeforeWebcilSize_UpdatesExactDefinedGlobal()
    {
        const string smallSource = "public static class SmallImp { public static int V() => 7; }";
        const string largeSource = "public static class LargeImp { public static int V() => 999999; public static string S() => new string('Z', 5000); }";

        var smallDll = CoreServicesTestSupport.CompileLibrary(_dir, "SmallImp", smallSource);
        var largeDll = CoreServicesTestSupport.CompileLibrary(_dir, "LargeImp", largeSource);
        var smallWebcil = ExtractWebcilPayloadFromPassiveWasm(WebcilContainer.Wrap(File.ReadAllBytes(smallDll)));

        // Build WASM with 2 imported globals (indices 0, 1) and 2 defined globals (indices 2 = webcilSize, 3 = sentinel 0x1234).
        const int sentinelValue = 0x1234;
        var wasmWithImports = BuildActiveWebcilWithImportedGlobals(
            smallWebcil,
            dataOffset: 1024,
            initialPages: 1,
            importedGlobalCount: 2,
            exportedGlobalIndex: 2,
            extraDefinedSentinel: sentinelValue);

        WebcilContainer.TryUnwrap(wasmWithImports, out _, out var meta).ShouldBeTrue();
        var rewrapped = WebcilContainer.Wrap(File.ReadAllBytes(largeDll), meta);
        var newPayload = ExtractWebcilPayloadFromActiveWasm(rewrapped);

        var definedGlobals = ReadAllI32Globals(rewrapped);
        definedGlobals.Count.ShouldBe(2);
        definedGlobals[0].ShouldBe(newPayload.Length);
        definedGlobals[1].ShouldBe(sentinelValue);

        // Edge case: if webcilSize points to an imported global index (< importedGlobalCount), SectionGlobal is left untouched.
        var wasmPointingToImport = BuildActiveWebcilWithImportedGlobals(
            smallWebcil,
            dataOffset: 1024,
            initialPages: 1,
            importedGlobalCount: 2,
            exportedGlobalIndex: 1,
            extraDefinedSentinel: sentinelValue);
        WebcilContainer.TryUnwrap(wasmPointingToImport, out _, out var metaImp).ShouldBeTrue();
        var rewrappedImp = WebcilContainer.Wrap(File.ReadAllBytes(largeDll), metaImp);
        var globalsImp = ReadAllI32Globals(rewrappedImp);
        globalsImp[0].ShouldBe(smallWebcil.Length);
        globalsImp[1].ShouldBe(sentinelValue);
    }

    [Fact]
    public void WebcilContainer_MalformedOverflowsAndInvalidLeb128_ReturnFalseCleanly()
    {
        // 1. Truncated WASM and truncated WbIL header
        WebcilContainer.IsWebcilWasm([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00]).ShouldBeFalse();
        WebcilContainer.TryUnwrap([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x0B, 0x01], out _, out _).ShouldBeFalse();

        // 2. VirtualAddress + vaSpan uint overflow inside WbIL section header
        var vaOverflowWebcil = BuildRawWebcilHeader(
            cliRva: 0x2000,
            sections: [(VSize: 0x0002_0000u, VAddr: 0xFFFF_F000u, RawSize: 0u, RawPtr: 0u)]);
        var vaOverflowWasm = WrapRawDataSegment(vaOverflowWebcil);
        WebcilContainer.TryUnwrap(vaOverflowWasm, out _, out _).ShouldBeFalse();

        // 3. AlignUp(maxVaEnd, sectionAlignment) uint overflow (0xFFFF_FE00 + 0x100 = 0xFFFF_FF00, aligned to 0x200 overflows uint)
        var alignOverflowWebcil = BuildRawWebcilHeader(
            cliRva: 0xFFFF_FE00u,
            sections: [(VSize: 0x0000_0100u, VAddr: 0xFFFF_FE00u, RawSize: 0u, RawPtr: 0u)]);
        WebcilContainer.TryUnwrap(WrapRawDataSegment(alignOverflowWebcil), out _, out _).ShouldBeFalse();

        // 4. Huge multi-section alignedRaw accumulation (> int.MaxValue) -> returns false cleanly, no OverflowException/OOM
        var sectionCount = 3000;
        var bigSectionSize = 0x0010_0000u; // 1 MB * 3000 > int.MaxValue
        var hugePayload = new byte[28 + sectionCount * 16 + (int)bigSectionSize];
        Encoding.ASCII.GetBytes("WbIL").CopyTo(hugePayload, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(hugePayload.AsSpan(8, 2), (ushort)sectionCount);
        BinaryPrimitives.WriteUInt32LittleEndian(hugePayload.AsSpan(12, 4), 0x2000u);
        var sharedRawPtr = (uint)(28 + sectionCount * 16);
        for (var i = 0; i < sectionCount; i++)
        {
            var off = 28 + i * 16;
            BinaryPrimitives.WriteUInt32LittleEndian(hugePayload.AsSpan(off + 0, 4), bigSectionSize);
            BinaryPrimitives.WriteUInt32LittleEndian(hugePayload.AsSpan(off + 4, 4), 0x2000u);
            BinaryPrimitives.WriteUInt32LittleEndian(hugePayload.AsSpan(off + 8, 4), bigSectionSize);
            BinaryPrimitives.WriteUInt32LittleEndian(hugePayload.AsSpan(off + 12, 4), sharedRawPtr);
        }
        WebcilContainer.TryUnwrap(WrapRawDataSegment(hugePayload), out _, out _).ShouldBeFalse();

        // 5. Invalid 5th-byte ULEB128 (0x10 has upper bits != 0; 0x80 continues to 6th byte)
        byte[] badUlebUpperBits = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x0B, 0x80, 0x80, 0x80, 0x80, 0x10];
        byte[] badUlebSixBytes = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x0B, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01];
        WebcilContainer.IsWebcilWasm(badUlebUpperBits).ShouldBeFalse();
        WebcilContainer.IsWebcilWasm(badUlebSixBytes).ShouldBeFalse();
        WebcilContainer.TryUnwrap(badUlebUpperBits, out _, out _).ShouldBeFalse();
        WebcilContainer.TryUnwrap(badUlebSixBytes, out _, out _).ShouldBeFalse();

        // 6. Invalid 5th-byte SLEB128 in active Data segment init expr
        var validDll = CoreServicesTestSupport.CompileLibrary(_dir, "SlebProbe", "public static class S { public static int X() => 1; }");
        var validWc = ExtractWebcilPayloadFromPassiveWasm(WebcilContainer.Wrap(File.ReadAllBytes(validDll)));
        byte[] badSlebPosSignMismatch = [0x80, 0x80, 0x80, 0x80, 0x08]; // bit3=1 but upper bits=0x00 instead of 0x70
        byte[] badSlebNegSignMismatch = [0x80, 0x80, 0x80, 0x80, 0x70]; // bit3=0 but upper bits=0x70 instead of 0x00
        WebcilContainer.IsWebcilWasm(WrapActiveWithRawInitExprSleb(validWc, badSlebPosSignMismatch)).ShouldBeFalse();
        WebcilContainer.IsWebcilWasm(WrapActiveWithRawInitExprSleb(validWc, badSlebNegSignMismatch)).ShouldBeFalse();
        WebcilContainer.TryUnwrap(WrapActiveWithRawInitExprSleb(validWc, badSlebPosSignMismatch), out _, out _).ShouldBeFalse();
        WebcilContainer.TryUnwrap(WrapActiveWithRawInitExprSleb(validWc, badSlebNegSignMismatch), out _, out _).ShouldBeFalse();

        // Valid extreme 5-byte SLEB128 (int.MaxValue = FF FF FF FF 07, int.MinValue = 80 80 80 80 78)
        byte[] validSlebMax = [0xFF, 0xFF, 0xFF, 0xFF, 0x07];
        byte[] validSlebMin = [0x80, 0x80, 0x80, 0x80, 0x78];
        WebcilContainer.TryUnwrap(WrapActiveWithRawInitExprSleb(validWc, validSlebMax), out _, out var maxMeta).ShouldBeTrue();
        maxMeta.DataOffset.ShouldBe(unchecked((uint)int.MaxValue));
        WebcilContainer.TryUnwrap(WrapActiveWithRawInitExprSleb(validWc, validSlebMin), out _, out var minMeta).ShouldBeTrue();
        minMeta.DataOffset.ShouldBe(unchecked((uint)int.MinValue));

        // 7. BuildWebcilPayload writes PointerToRawData = 0 when SizeOfRawData == 0
        var peWithZeroRawSection = BuildPeWithZeroRawSection(File.ReadAllBytes(validDll));
        var wrappedZero = WebcilContainer.Wrap(peWithZeroRawSection);
        var wcWithZero = ExtractWebcilPayloadFromPassiveWasm(wrappedZero);
        var secCount = BinaryPrimitives.ReadUInt16LittleEndian(wcWithZero.AsSpan(8, 2));
        secCount.ShouldBeGreaterThanOrEqualTo((ushort)2);
        var lastSecOffset = 28 + (secCount - 1) * 16;
        var lastRawSize = BinaryPrimitives.ReadUInt32LittleEndian(wcWithZero.AsSpan(lastSecOffset + 8, 4));
        var lastRawPtr = BinaryPrimitives.ReadUInt32LittleEndian(wcWithZero.AsSpan(lastSecOffset + 12, 4));
        lastRawSize.ShouldBe(0u);
        lastRawPtr.ShouldBe(0u);
    }

    #endregion

    #region Automatic Unity & Blazor Exclusions

    [Fact]
    public async Task ApplyProfileExclusions_UnityIl2Cpp_PreservesSerializeFieldAndLifecycleMethods_WhileRenamingPrivateHelpers()
    {
        const string source = """
            using System;

            namespace UnityEngine
            {
                [AttributeUsage(AttributeTargets.Field)]
                public sealed class SerializeField : Attribute { }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class ContextMenu : Attribute
                {
                    public ContextMenu(string name) { }
                }

                public class MonoBehaviour { }
            }

            namespace Game
            {
                public class PlayerController : UnityEngine.MonoBehaviour
                {
                    [UnityEngine.SerializeField]
                    private int _startingHealth = 100;

                    private int _secretMultiplier = 3;

                    private void Awake() => _startingHealth += 1;
                    private void Start() => _secretMultiplier += ComputeSecretBonus(2);
                    private void Update() => _startingHealth += _secretMultiplier;

                    [UnityEngine.ContextMenu("Reset")]
                    private void ResetFromMenu() => _startingHealth = 100;

                    private int ComputeSecretBonus(int level) => level * _secretMultiplier;
                }
            }
            """;

        var inputDll = CoreServicesTestSupport.CompileLibrary(_dir, "UnityProfileAutoExcl", source);
        var outputDll = Path.Combine(_dir, "UnityProfileAutoExcl.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = RuntimeProfile.UnityIl2Cpp;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var module = ModuleDefMD.Load(File.ReadAllBytes(outputDll));
        module.Types.ShouldContain(t => t.FullName == "UnityEngine.MonoBehaviour");
        module.Types.ShouldContain(t => t.FullName == "UnityEngine.SerializeField");

        var renamedController = result.SymbolMap["Type:Game.PlayerController"];
        var controller = module.Types.Single(t => t.Name == renamedController);
        controller.Fields.ShouldContain(f => f.Name == "_startingHealth");
        controller.Fields.ShouldNotContain(f => f.Name == "_secretMultiplier");
        controller.Methods.ShouldContain(m => m.Name == "Awake");
        controller.Methods.ShouldContain(m => m.Name == "Start");
        controller.Methods.ShouldContain(m => m.Name == "Update");
        controller.Methods.ShouldContain(m => m.Name == "ResetFromMenu");
        controller.Methods.ShouldNotContain(m => m.Name == "ComputeSecretBonus");
    }

    [Fact]
    public async Task ApplyProfileExclusions_BlazorWasm_PreservesAttributesAndLifecycleMethods_WhileRenamingPrivateLogic()
    {
        const string source = """
            using System;

            namespace Microsoft.AspNetCore.Components
            {
                [AttributeUsage(AttributeTargets.Property)]
                public sealed class ParameterAttribute : Attribute { }

                [AttributeUsage(AttributeTargets.Property)]
                public sealed class InjectAttribute : Attribute { }

                public class ComponentBase { }
            }

            namespace Microsoft.JSInterop
            {
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class JSInvokableAttribute : Attribute { }
            }

            namespace MyBlazorApp
            {
                public class CounterComponent : Microsoft.AspNetCore.Components.ComponentBase
                {
                    [Microsoft.AspNetCore.Components.Parameter]
                    public int StepSize { get; set; } = 1;

                    [Microsoft.AspNetCore.Components.Inject]
                    public string? ServiceUrl { get; set; }

                    private int _privateCounter;

                    public void BuildRenderTree() => _privateCounter += StepSize;
                    public void OnInitializedAsync() => _privateCounter = FormatPrivateStep(StepSize);

                    [Microsoft.JSInterop.JSInvokable]
                    public static int NotifyFromJs(int x) => FormatPrivateStep(x);

                    private static int FormatPrivateStep(int value) => value * 11;
                }
            }
            """;

        var inputDll = CoreServicesTestSupport.CompileLibrary(_dir, "BlazorProfileAutoExcl", source);
        var outputDll = Path.Combine(_dir, "BlazorProfileAutoExcl.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = RuntimeProfile.BlazorWasm;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var module = ModuleDefMD.Load(File.ReadAllBytes(outputDll));
        module.Types.ShouldContain(t => t.FullName == "Microsoft.AspNetCore.Components.ParameterAttribute");
        module.Types.ShouldContain(t => t.FullName == "Microsoft.JSInterop.JSInvokableAttribute");

        var renamedComponent = result.SymbolMap["Type:MyBlazorApp.CounterComponent"];
        var component = module.Types.Single(t => t.Name == renamedComponent);
        component.Properties.ShouldContain(p => p.Name == "StepSize");
        component.Properties.ShouldContain(p => p.Name == "ServiceUrl");
        component.Methods.ShouldContain(m => m.Name == "BuildRenderTree");
        component.Methods.ShouldContain(m => m.Name == "OnInitializedAsync");
        component.Methods.ShouldContain(m => m.Name == "NotifyFromJs");
        component.Methods.ShouldNotContain(m => m.Name == "FormatPrivateStep");
        component.Fields.ShouldNotContain(f => f.Name == "_privateCounter");
    }

    [Fact]
    public void SettingsPreparer_AppliesProfileExclusions_WithoutMutatingOriginalSettings_AndDeduplicatesCaseInsensitively()
    {
        var original = new ObfySettings
        {
            Level = ObfuscationLevel.Standard,
            RuntimeProfile = RuntimeProfile.UnityIl2Cpp,
            Exclusions =
            {
                Namespaces = ["Custom.Keep", "unityengine"],
                Methods = ["CustomEntry", "awake"],
                Attributes = ["CustomAttr"]
            }
        };

        var ok = SettingsPreparer.TryPrepare(original, NullLogger.Instance, out var prepared, out _, out var failure);
        ok.ShouldBeTrue(failure?.ErrorMessage);
        prepared.ShouldNotBeNull();

        // Caller's original settings object must remain untouched
        original.Exclusions.Namespaces.ShouldBe(["Custom.Keep", "unityengine"]);
        original.Exclusions.Methods.ShouldBe(["CustomEntry", "awake"]);
        original.Exclusions.Attributes.ShouldBe(["CustomAttr"]);

        // Prepared clone preserves user items and merges Unity framework namespaces only (not lifecycle Methods or Attributes,
        // which are handled rename-only inside SymbolRenamingObfuscator so method bodies stay protected).
        prepared.Exclusions.Namespaces.ShouldContain("Custom.Keep");
        prepared.Exclusions.Namespaces.Count(n => string.Equals(n, "UnityEngine", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
        prepared.Exclusions.Namespaces.ShouldContain("UnityEngine.*");
        prepared.Exclusions.Methods.ShouldBe(["CustomEntry", "awake"]);
        prepared.Exclusions.Attributes.ShouldBe(["CustomAttr"]);
    }

    [Fact]
    public async Task ProfilePreservation_UnityAndBlazor_KeepsRequiredNamesWhileObfuscatingBodiesAndRenamingPlainClasses()
    {
        const string unitySource = """
            using System;

            namespace UnityEngine
            {
                [AttributeUsage(AttributeTargets.Field)]
                public sealed class SerializeField : Attribute { }

                public class MonoBehaviour { }
            }

            namespace Game
            {
                public class PlayerController : UnityEngine.MonoBehaviour
                {
                    [UnityEngine.SerializeField]
                    private int _health = 100;

                    public string Update()
                    {
                        int bonus = 0;
                        for (int i = 0; i < 4; i++)
                            bonus += (i ^ 7) + _health;
                        return "unity-update-body-secret:" + HelperCalc(bonus);
                    }

                    private int HelperCalc(int x) => x ^ 0x13572468;
                }

                public class LicenseManager
                {
                    public int Start() => 42;
                }

                public class Helper
                {
                    public int Update() => 77;
                }
            }
            """;

        var unityIn = CoreServicesTestSupport.CompileLibrary(_dir, "UnityBodyProt", unitySource);
        var unityOut = Path.Combine(_dir, "UnityBodyProt.obf.dll");
        var unitySettings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.UnityIl2Cpp,
            StringEncryption = { Enabled = true },
            ConstantEncryption = { Enabled = true },
            ControlFlow = { Enabled = true, Intensity = 80 },
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var unityResult = await service.ObfuscateAsync(unityIn, unityOut, unitySettings);
        unityResult.Success.ShouldBeTrue(unityResult.ErrorMessage);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(unityOut)))
        {
            var ctrl = mod.Types.Single(t => t.Name == unityResult.SymbolMap["Type:Game.PlayerController"]);
            ctrl.Fields.ShouldContain(f => f.Name == "_health");
            ctrl.Methods.ShouldContain(m => m.Name == "Update");
            ctrl.Methods.ShouldNotContain(m => m.Name == "HelperCalc");

            // Plain non-Unity classes MUST have Start/Update renamed!
            var lic = mod.Types.Single(t => t.Name == unityResult.SymbolMap["Type:Game.LicenseManager"]);
            lic.Methods.ShouldNotContain(m => m.Name == "Start");
            var helper = mod.Types.Single(t => t.Name == unityResult.SymbolMap["Type:Game.Helper"]);
            helper.Methods.ShouldNotContain(m => m.Name == "Update");

            // Update() body MUST still be obfuscated (string encrypted + virtualized or control-flow obfuscated)!
            var allStrings = string.Join("\n", mod.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as string)
                .Where(s => s is not null));
            allStrings.ShouldNotContain("unity-update-body-secret:");
            unityResult.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
            unityResult.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);
        }

        const string blazorSource = """
            using System;

            namespace Microsoft.AspNetCore.Components
            {
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class RouteAttribute : Attribute
                {
                    public RouteAttribute(string template) => Template = template;
                    public string Template { get; }
                }

                [AttributeUsage(AttributeTargets.Property)]
                public sealed class ParameterAttribute : Attribute { }

                public class ComponentBase { }
            }

            namespace MyApp.Pages
            {
                [Microsoft.AspNetCore.Components.Route("/secret")]
                public class SecretPage : Microsoft.AspNetCore.Components.ComponentBase
                {
                    [Microsoft.AspNetCore.Components.Parameter]
                    public int Factor { get; set; } = 3;

                    private int _secretState = 9;

                    public string OnInitializedAsync()
                    {
                        int acc = _secretState;
                        for (int i = 0; i < 5; i++)
                            acc += i * Factor;
                        return "blazor-route-body-secret:" + PrivateHelper(acc);
                    }

                    private int PrivateHelper(int v) => v ^ 0x2468ACE0;
                }

                public class PlainService
                {
                    public string OnInitializedAsync() => "ok";
                }
            }
            """;

        var blazorIn = CoreServicesTestSupport.CompileLibrary(_dir, "BlazorBodyProt", blazorSource);
        var blazorOut = Path.Combine(_dir, "BlazorBodyProt.obf.dll");
        var blazorSettings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.BlazorWasm,
            StringEncryption = { Enabled = true },
            ConstantEncryption = { Enabled = true },
            ControlFlow = { Enabled = true, Intensity = 80 },
            Virtualization = { Enabled = true, MaxMethods = 16 },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false }
        };

        var blazorResult = await service.ObfuscateAsync(blazorIn, blazorOut, blazorSettings);
        blazorResult.Success.ShouldBeTrue(blazorResult.ErrorMessage);

        using (var mod = ModuleDefMD.Load(File.ReadAllBytes(blazorOut)))
        {
            var pageName = blazorResult.SymbolMap["Type:MyApp.Pages.SecretPage"];
            var page = mod.Types.Single(t => t.Name == pageName);
            page.CustomAttributes.ShouldContain(a => a.TypeFullName == "Microsoft.AspNetCore.Components.RouteAttribute");
            page.Properties.ShouldContain(p => p.Name == "Factor");
            page.Methods.ShouldContain(m => m.Name == "OnInitializedAsync");
            page.Methods.ShouldNotContain(m => m.Name == "PrivateHelper");
            page.Fields.ShouldNotContain(f => f.Name == "_secretState");

            // Plain non-ComponentBase class MUST have OnInitializedAsync renamed!
            var plain = mod.Types.Single(t => t.Name == blazorResult.SymbolMap["Type:MyApp.Pages.PlainService"]);
            plain.Methods.ShouldNotContain(m => m.Name == "OnInitializedAsync");

            // [Route] component body MUST NOT be excluded from StringEncryption / Virtualization!
            var allStrings = string.Join("\n", mod.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as string)
                .Where(s => s is not null));
            allStrings.ShouldNotContain("blazor-route-body-secret:");
            blazorResult.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
            blazorResult.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);

            var routeAttr = page.CustomAttributes.Single(a => a.TypeFullName == "Microsoft.AspNetCore.Components.RouteAttribute");
            routeAttr.ConstructorArguments[0].Value!.ToString().ShouldBe("/secret");
        }

        // Verify obfuscated SecretPage actually executes identically!
        var pageOutTypeName = blazorResult.SymbolMap["Type:MyApp.Pages.SecretPage"];
        WithLoadedStream(File.ReadAllBytes(blazorOut), asm =>
        {
            var pageType = asm.GetTypes().Single(t => t.Name == pageOutTypeName);
            var instance = Activator.CreateInstance(pageType)!;
            var actual = (string)pageType.GetMethod("OnInitializedAsync")!.Invoke(instance, null)!;
            actual.ShouldBe("blazor-route-body-secret:" + ((9 + (0 + 3 + 6 + 9 + 12)) ^ 0x2468ACE0));
            return 0;
        });
    }

    [Fact]
    public void ObfuscatorHelpers_MatchesAttribute_DoesNotDegenerateStarAttributeToWildcard()
    {
        ObfuscatorHelpers.MatchesAttribute("UnityEngine.SerializeField", "*Attribute").ShouldBeFalse();
        ObfuscatorHelpers.MatchesAttribute("MyCustomMarker", "*Attribute").ShouldBeFalse();
        ObfuscatorHelpers.MatchesAttribute("System.ObsoleteAttribute", "*Attribute").ShouldBeTrue();
        ObfuscatorHelpers.MatchesAttribute("System.Serializable", "SerializableAttribute").ShouldBeTrue();
    }

    #endregion

    #region Unity link.xml Generator

    [Fact]
    public async Task UnityLinkXmlGenerator_Generate_UsesPostRenameHelperFullNames()
    {
        const string source = """
            public static class GameLogic
            {
                public static string GetSecret() => "secret-unity-literal";
            }
            """;

        var dllPath = CoreServicesTestSupport.CompileLibrary(_dir, "UnityLinkRename", source);
        var bytes = await File.ReadAllBytesAsync(dllPath);
        using var module = ModuleDefMD.Load(bytes);

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = RuntimeProfile.UnityIl2Cpp;
        settings.StringEncryption.Enabled = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.Mode = NamingMode.Sequential;
        settings.SymbolRenaming.PreservePublicApi = false;

        var context = PipelineContext.ForAssembly(module, settings);
        (await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance).ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance).ObfuscateAsync(context)).Success.ShouldBeTrue();

        context.InjectedHelperMap.ShouldNotBeEmpty();
        var expectedNames = context.InjectedHelperMap.Keys.Select(t => t.FullName).ToList();
        expectedNames.ShouldNotContain("Obfy.Runtime.<StringDecryptor>");

        var xml = UnityLinkXmlGenerator.Generate(module, context);
        var doc = XDocument.Parse(xml);

        var assemblyEl = doc.Root!.Elements("assembly").ShouldHaveSingleItem();
        assemblyEl.Attribute("fullname")!.Value.ShouldBe("UnityLinkRename");

        var preservedTypes = assemblyEl.Elements("type").Select(e =>
        {
            e.Attribute("preserve")!.Value.ShouldBe("all");
            return e.Attribute("fullname")!.Value;
        }).ToList();

        preservedTypes.ShouldBe(expectedNames, ignoreOrder: true);
    }

    [Fact]
    public void UnityLinkXmlGenerator_WriteAlongside_MergesTwoAssembliesIntoSingleLinkXml_AndSkipsNonUnity()
    {
        var outDir = Path.Combine(_dir, "unity-out");
        Directory.CreateDirectory(outDir);
        var linkPath = Path.Combine(outDir, "link.xml");
        File.WriteAllText(linkPath, """
            <linker>
              <assembly fullname="ThirdParty.Keep">
                <type fullname="ThirdParty.Entry" preserve="all" />
              </assembly>
            </linker>
            """);

        var (mod1, ctx1) = MakeModuleWithHelper("Game.Core", "Obfy.Runtime", "HelperA", RuntimeProfile.UnityIl2Cpp);
        var (mod2, ctx2) = MakeModuleWithHelper("Game.UI", "Obfy.Runtime", "HelperB", RuntimeProfile.UnityIl2Cpp);

        var path1 = UnityLinkXmlGenerator.WriteAlongside(Path.Combine(outDir, "Game.Core.dll"), mod1, ctx1);
        var path2 = UnityLinkXmlGenerator.WriteAlongside(Path.Combine(outDir, "Game.UI.dll"), mod2, ctx2);

        path1.ShouldBe(linkPath);
        path2.ShouldBe(linkPath);

        var doc = XDocument.Load(linkPath);
        var assemblies = doc.Root!.Elements("assembly").ToDictionary(
            e => e.Attribute("fullname")!.Value,
            e => e.Elements("type").Select(t => (FullName: t.Attribute("fullname")!.Value, Preserve: t.Attribute("preserve")!.Value)).ToList());

        assemblies.Keys.ShouldContain("ThirdParty.Keep");
        assemblies.Keys.ShouldContain("Game.Core");
        assemblies.Keys.ShouldContain("Game.UI");
        assemblies["ThirdParty.Keep"].ShouldContain(("ThirdParty.Entry", "all"));
        assemblies["Game.Core"].ShouldContain(("Obfy.Runtime.HelperA", "all"));
        assemblies["Game.UI"].ShouldContain(("Obfy.Runtime.HelperB", "all"));

        // Non-Unity profile should not write link.xml
        var nonUnityDir = Path.Combine(_dir, "non-unity");
        var (mod3, ctx3) = MakeModuleWithHelper("App.Net", "Obfy.Runtime", "HelperC", RuntimeProfile.Default);
        UnityLinkXmlGenerator.WriteAlongside(Path.Combine(nonUnityDir, "App.Net.dll"), mod3, ctx3).ShouldBeNull();
        File.Exists(Path.Combine(nonUnityDir, "link.xml")).ShouldBeFalse();
    }

    [Fact]
    public async Task ObfuscationService_UnityIl2Cpp_WritesLinkXmlWithFinalRenamedHelpers()
    {
        const string source = """
            public static class UnityServiceSample
            {
                public static string GetToken() => "unity-link-xml-secret";

                public static int Calculate(int n)
                {
                    int total = 5;
                    for (int i = 0; i < n; i++)
                        total += i * 3;
                    return total;
                }
            }
            """;

        var inputDll = CoreServicesTestSupport.CompileLibrary(_dir, "UnityE2ELink", source);
        var outDir = Path.Combine(_dir, "e2e-unity-out");
        Directory.CreateDirectory(outDir);
        var outputDll = Path.Combine(outDir, "UnityE2ELink.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = RuntimeProfile.UnityIl2Cpp;
        settings.StringEncryption.Enabled = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        settings.Virtualization.Enabled = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputDll, outputDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var linkXmlPath = Path.Combine(outDir, "link.xml");
        File.Exists(linkXmlPath).ShouldBeTrue();

        var doc = XDocument.Load(linkXmlPath);
        var asmEl = doc.Root!.Elements("assembly").ShouldHaveSingleItem();
        asmEl.Attribute("fullname")!.Value.ShouldBe("UnityE2ELink");

        var preservedFullNames = asmEl.Elements("type").Select(t => t.Attribute("fullname")!.Value).ToList();
        preservedFullNames.ShouldNotBeEmpty();

        using var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputDll));
        var actualTypeNames = obfModule.GetTypes().Select(t => t.FullName).ToHashSet(StringComparer.Ordinal);
        foreach (var preserved in preservedFullNames)
            actualTypeNames.ShouldContain(preserved);
    }

    #endregion

    #region Helpers

    private static (ModuleDefUser Module, PipelineContext Context) MakeModuleWithHelper(
        string assemblyName, string helperNamespace, string helperName, RuntimeProfile profile)
    {
        var module = new ModuleDefUser(assemblyName + ".dll");
        new AssemblyDefUser(assemblyName, new Version(1, 0, 0, 0)).Modules.Add(module);
        var helper = new TypeDefUser(helperNamespace, helperName, module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(helper);

        var context = PipelineContext.ForAssembly(module, new ObfySettings { RuntimeProfile = profile });
        RuntimeInjection.Register(context, helper);
        return (module, context);
    }

    private static T WithLoadedStream<T>(byte[] peBytes, Func<Assembly, T> body)
    {
        var alc = new AssemblyLoadContext($"wave5a-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(peBytes, writable: false);
            return body(alc.LoadFromStream(ms));
        }
        finally
        {
            alc.Unload();
        }
    }

    private static byte[] ExtractWebcilPayloadFromPassiveWasm(byte[] wasm)
    {
        var pos = 8;
        while (pos < wasm.Length)
        {
            var id = wasm[pos++];
            var size = ReadUleb(wasm, ref pos);
            if (id == 11) // Data section
            {
                var p = pos;
                _ = ReadUleb(wasm, ref p); // segCount (2)
                // segment 0
                _ = ReadUleb(wasm, ref p); // flag
                var seg0Len = ReadUleb(wasm, ref p);
                p += (int)seg0Len;
                // segment 1
                _ = ReadUleb(wasm, ref p); // flag
                var seg1Len = ReadUleb(wasm, ref p);
                return wasm.AsSpan(p, (int)seg1Len).ToArray();
            }
            pos += (int)size;
        }
        throw new InvalidOperationException("No Data section found.");
    }

    private static byte[] ExtractWebcilPayloadFromActiveWasm(byte[] wasm)
    {
        var pos = 8;
        while (pos < wasm.Length)
        {
            var id = wasm[pos++];
            var size = ReadUleb(wasm, ref pos);
            if (id == 11)
            {
                var p = pos;
                _ = ReadUleb(wasm, ref p); // segCount
                _ = ReadUleb(wasm, ref p); // flags (0)
                while (wasm[p++] != 0x0B) { } // skip init expr
                var segLen = ReadUleb(wasm, ref p);
                return wasm.AsSpan(p, (int)segLen).ToArray();
            }
            pos += (int)size;
        }
        throw new InvalidOperationException("No Data section found.");
    }

    private static int ReadSingleI32Global(byte[] wasm)
    {
        var pos = 8;
        while (pos < wasm.Length)
        {
            var id = wasm[pos++];
            var size = ReadUleb(wasm, ref pos);
            if (id == 6) // Global section
            {
                var p = pos;
                _ = ReadUleb(wasm, ref p); // count
                p += 2; // valtype + mutability
                p++; // 0x41 (i32.const)
                return ReadSleb(wasm, ref p);
            }
            pos += (int)size;
        }
        throw new InvalidOperationException("No Global section found.");
    }

    private static int ReadSleb(byte[] data, ref int pos)
    {
        int value = 0;
        var shift = 0;
        byte b;
        do
        {
            b = data[pos++];
            value |= (b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if (shift < 32 && (b & 0x40) != 0)
            value |= ~0 << shift;
        return value;
    }

    private static byte[] BuildSyntheticActiveWebcilWasm(byte[] webcilPayload, uint dataOffset, uint initialPages)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);

        // Memory section (5): 1 memory with initialPages
        using (var mem = new MemoryStream())
        {
            mem.WriteByte(1);
            mem.WriteByte(0); // flags: no max
            WriteUleb(mem, initialPages);
            WriteWasmSection(ms, 5, mem.ToArray());
        }

        // Global section (6): global 0 = i32 webcilSize
        using (var glob = new MemoryStream())
        {
            glob.WriteByte(1);
            glob.WriteByte(0x7F);
            glob.WriteByte(0x00);
            glob.WriteByte(0x41);
            WriteSleb(glob, webcilPayload.Length);
            glob.WriteByte(0x0B);
            WriteWasmSection(ms, 6, glob.ToArray());
        }

        // Export section (7): export "webcilSize" -> global 0
        using (var exp = new MemoryStream())
        {
            exp.WriteByte(1);
            var name = System.Text.Encoding.UTF8.GetBytes("webcilSize");
            WriteUleb(exp, (uint)name.Length);
            exp.Write(name);
            exp.WriteByte(0x03);
            exp.WriteByte(0x00);
            WriteWasmSection(ms, 7, exp.ToArray());
        }

        // Data section (11): 1 active segment at i32.const dataOffset
        using (var data = new MemoryStream())
        {
            data.WriteByte(1);
            data.WriteByte(0); // active, mem 0
            data.WriteByte(0x41); // i32.const
            WriteSleb(data, unchecked((int)dataOffset));
            data.WriteByte(0x0B); // end
            WriteUleb(data, (uint)webcilPayload.Length);
            data.Write(webcilPayload);
            WriteWasmSection(ms, 11, data.ToArray());
        }

        return ms.ToArray();
    }

    private static void WriteWasmSection(Stream s, byte id, byte[] payload)
    {
        s.WriteByte(id);
        WriteUleb(s, (uint)payload.Length);
        s.Write(payload);
    }

    private static uint ReadUleb(byte[] data, ref int pos)
    {
        uint val = 0;
        var shift = 0;
        while (true)
        {
            var b = data[pos++];
            val |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return val;
            shift += 7;
        }
    }

    private static void WriteUleb(Stream s, uint value)
    {
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) b |= 0x80;
            s.WriteByte(b);
        } while (value != 0);
    }

    private static void WriteSleb(Stream s, int value)
    {
        var more = true;
        while (more)
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            var sign = (b & 0x40) != 0;
            if ((value == 0 && !sign) || (value == -1 && sign)) more = false;
            else b |= 0x80;
            s.WriteByte(b);
        }
    }

    private static byte[] BuildActiveWebcilWithImportedGlobals(
        byte[] webcilPayload,
        uint dataOffset,
        uint initialPages,
        int importedGlobalCount,
        uint exportedGlobalIndex,
        int extraDefinedSentinel)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);

        // Import section (2): N imported i32 globals before defined globals.
        using (var imp = new MemoryStream())
        {
            WriteUleb(imp, (uint)importedGlobalCount);
            for (var i = 0; i < importedGlobalCount; i++)
            {
                WriteUleb(imp, 3);
                imp.Write(System.Text.Encoding.UTF8.GetBytes("env"));
                var nameBytes = System.Text.Encoding.UTF8.GetBytes($"g{i}");
                WriteUleb(imp, (uint)nameBytes.Length);
                imp.Write(nameBytes);
                imp.WriteByte(0x03); // global
                imp.WriteByte(0x7F); // i32
                imp.WriteByte(0x00); // const
            }
            WriteWasmSection(ms, 2, imp.ToArray());
        }

        // Memory section (5)
        using (var mem = new MemoryStream())
        {
            mem.WriteByte(1);
            mem.WriteByte(0);
            WriteUleb(mem, initialPages);
            WriteWasmSection(ms, 5, mem.ToArray());
        }

        // Global section (6): 2 defined globals (defined 0 = webcilPayload.Length, defined 1 = extraDefinedSentinel)
        using (var glob = new MemoryStream())
        {
            glob.WriteByte(2);
            glob.WriteByte(0x7F);
            glob.WriteByte(0x00);
            glob.WriteByte(0x41);
            WriteSleb(glob, webcilPayload.Length);
            glob.WriteByte(0x0B);

            glob.WriteByte(0x7F);
            glob.WriteByte(0x00);
            glob.WriteByte(0x41);
            WriteSleb(glob, extraDefinedSentinel);
            glob.WriteByte(0x0B);
            WriteWasmSection(ms, 6, glob.ToArray());
        }

        // Export section (7): export "webcilSize" -> exportedGlobalIndex
        using (var exp = new MemoryStream())
        {
            exp.WriteByte(1);
            var name = System.Text.Encoding.UTF8.GetBytes("webcilSize");
            WriteUleb(exp, (uint)name.Length);
            exp.Write(name);
            exp.WriteByte(0x03);
            WriteUleb(exp, exportedGlobalIndex);
            WriteWasmSection(ms, 7, exp.ToArray());
        }

        // Data section (11): active segment at dataOffset
        using (var data = new MemoryStream())
        {
            data.WriteByte(1);
            data.WriteByte(0);
            data.WriteByte(0x41);
            WriteSleb(data, unchecked((int)dataOffset));
            data.WriteByte(0x0B);
            WriteUleb(data, (uint)webcilPayload.Length);
            data.Write(webcilPayload);
            WriteWasmSection(ms, 11, data.ToArray());
        }

        return ms.ToArray();
    }

    private static List<int> ReadAllI32Globals(byte[] wasm)
    {
        var values = new List<int>();
        var pos = 8;
        while (pos < wasm.Length)
        {
            var id = wasm[pos++];
            var size = ReadUleb(wasm, ref pos);
            if (id == 6)
            {
                var p = pos;
                var count = ReadUleb(wasm, ref p);
                for (uint i = 0; i < count; i++)
                {
                    p += 2; // valtype + mutability
                    p++; // 0x41
                    values.Add(ReadSleb(wasm, ref p));
                    p++; // 0x0B
                }
                return values;
            }
            pos += (int)size;
        }
        return values;
    }

    private static byte[] BuildRawWebcilHeader(
        uint cliRva,
        IReadOnlyList<(uint VSize, uint VAddr, uint RawSize, uint RawPtr)> sections)
    {
        var bytes = new byte[28 + sections.Count * 16];
        System.Text.Encoding.ASCII.GetBytes("WbIL").CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), (ushort)sections.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), cliRva);
        for (var i = 0; i < sections.Count; i++)
        {
            var off = 28 + i * 16;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 0, 4), sections[i].VSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 4, 4), sections[i].VAddr);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 8, 4), sections[i].RawSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 12, 4), sections[i].RawPtr);
        }
        return bytes;
    }

    private static byte[] WrapRawDataSegment(byte[] segmentPayload)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        using var data = new MemoryStream();
        data.WriteByte(1); // 1 segment
        data.WriteByte(1); // passive
        WriteUleb(data, (uint)segmentPayload.Length);
        data.Write(segmentPayload);
        WriteWasmSection(ms, 11, data.ToArray());
        return ms.ToArray();
    }

    private static byte[] WrapActiveWithRawInitExprSleb(byte[] webcilPayload, byte[] rawSlebBytes)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        using var data = new MemoryStream();
        data.WriteByte(1);
        data.WriteByte(0); // active
        data.WriteByte(0x41); // i32.const
        data.Write(rawSlebBytes);
        data.WriteByte(0x0B); // end
        WriteUleb(data, (uint)webcilPayload.Length);
        data.Write(webcilPayload);
        WriteWasmSection(ms, 11, data.ToArray());
        return ms.ToArray();
    }

    private static byte[] BuildPeWithZeroRawSection(byte[] originalPe)
    {
        var pe = (byte[])originalPe.Clone();
        var lfanew = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(0x3C, 4));
        var numSectionsOffset = lfanew + 6;
        var numSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(numSectionsOffset, 2));
        var optHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(lfanew + 20, 2));
        var secTableStart = lfanew + 24 + optHeaderSize;
        var firstSecOffset = secTableStart;
        // Require slack space between the last section header and the first section raw data to append one empty section header.
        var newSecHeaderOffset = secTableStart + numSections * 40;
        var firstRawPtr = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(firstSecOffset + 20, 4));
        if (newSecHeaderOffset + 40 > firstRawPtr)
            throw new InvalidOperationException("Not enough PE header slack for extra test section.");

        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(numSectionsOffset, 2), (ushort)(numSections + 1));
        var lastSh = pe.AsSpan(newSecHeaderOffset, 40);
        lastSh.Clear();
        System.Text.Encoding.ASCII.GetBytes(".empty\0\0").CopyTo(lastSh[..8]);
        var prevVa = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(newSecHeaderOffset - 40 + 12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(lastSh[8..12], 0x200u);        // VirtualSize
        BinaryPrimitives.WriteUInt32LittleEndian(lastSh[12..16], prevVa + 0x2000u); // VirtualAddress
        BinaryPrimitives.WriteUInt32LittleEndian(lastSh[16..20], 0u);           // SizeOfRawData = 0
        BinaryPrimitives.WriteUInt32LittleEndian(lastSh[20..24], 0u);           // PointerToRawData = 0
        BinaryPrimitives.WriteUInt32LittleEndian(lastSh[36..40], 0x40000040u);  // CNT_INITIALIZED_DATA | MEM_READ
        var sizeOfImageOffset = lfanew + 24 + 56;
        var prevSizeOfImage = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(sizeOfImageOffset, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sizeOfImageOffset, 4), Math.Max(prevSizeOfImage, prevVa + 0x4000u));
        return pe;
    }

    #endregion
}
