using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Autofac;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public sealed class Wave16NativeHostBundleAndJitHookUnitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"obfy-wave16-unit-{Guid.NewGuid():N}");

    public Wave16NativeHostBundleAndJitHookUnitTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    [InlineData("linux-x64")]
    [InlineData("osx-arm64")]
    public void RuntimeProfileGating_AllowsJitHookAndSingleFileBundle_OnAllNativeRids(string rid)
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Protection = { MethodEncryption = true, JitHookMethodEncryption = true },
            Packing = { Enabled = true, Rid = rid, SelfContained = true, SingleFileBundle = true }
        };
        var warnings = new List<string>();

        RuntimeProfileGating.Apply(settings, warnings);

        settings.Protection.JitHookMethodEncryption.ShouldBeTrue();
        settings.Packing.SelfContained.ShouldBeTrue();
        settings.Packing.SingleFileBundle.ShouldBeTrue();
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public void RuntimeProfileGating_RejectsSingleFileBundle_WithoutSelfContainedOrNativePacking()
    {
        var noSelfContained = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "win-x64", SelfContained = false, SingleFileBundle = true }
        };
        var w1 = new List<string>();
        RuntimeProfileGating.Apply(noSelfContained, w1);
        noSelfContained.Packing.SingleFileBundle.ShouldBeFalse();
        w1.ShouldContain(w => w.Contains("singleFileBundle", StringComparison.OrdinalIgnoreCase));

        var unpacked = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = false, Rid = "win-x64", SelfContained = true, SingleFileBundle = true }
        };
        var w2 = new List<string>();
        RuntimeProfileGating.Apply(unpacked, w2);
        unpacked.Packing.SingleFileBundle.ShouldBeFalse();
        w2.ShouldContain(w => w.Contains("singleFileBundle", StringComparison.OrdinalIgnoreCase));

        var portable = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "portable", SelfContained = true, SingleFileBundle = true }
        };
        var w3 = new List<string>();
        RuntimeProfileGating.Apply(portable, w3);
        portable.Packing.SelfContained.ShouldBeFalse();
        portable.Packing.SingleFileBundle.ShouldBeFalse();
        w3.ShouldContain(w => w.Contains("selfContained", StringComparison.OrdinalIgnoreCase));
        w3.ShouldContain(w => w.Contains("singleFileBundle", StringComparison.OrdinalIgnoreCase));

        var aot = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.NativeAot,
            Protection = { MethodEncryption = true, JitHookMethodEncryption = true },
            Packing = { Enabled = true, Rid = "win-x64", SelfContained = true, SingleFileBundle = true }
        };
        var w4 = new List<string>();
        RuntimeProfileGating.Apply(aot, w4);
        aot.Packing.Enabled.ShouldBeFalse();
        aot.Packing.SelfContained.ShouldBeFalse();
        aot.Packing.SingleFileBundle.ShouldBeFalse();
        aot.Protection.JitHookMethodEncryption.ShouldBeFalse();
    }

    [Theory]
    [InlineData("host/fxr/10.0.1/hostfxr.dll", true)]
    [InlineData("shared/Microsoft.NETCore.App/10.0.1/coreclr.dll", true)]
    [InlineData("hostfxr.dll", true)]
    [InlineData("", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("\\windows\\system32\\cmd.exe", false)]
    [InlineData("../escape.dll", false)]
    [InlineData("host/../escape.dll", false)]
    [InlineData("host/./file.dll", false)]
    [InlineData("host//file.dll", false)]
    [InlineData("host/dir/", false)]
    [InlineData("C:ads.dll", false)]
    [InlineData("host\\fxr\\hostfxr.dll", false)]
    [InlineData("bad\0name.dll", false)]
    [InlineData("bad\nname.dll", false)]
    public void NativePacker_BundlePathSafety_ValidatesStrictly(string path, bool expectedSafe)
    {
        NativePacker.IsBundlePathSafe(path).ShouldBe(expectedSafe);
    }

    [Fact]
    public void NativePacker_BundlePathSafety_RejectsOverlongPath()
    {
        var maxPath = new string('a', NativePacker.BundleArchive.MaxPathBytes);
        var tooLong = new string('a', NativePacker.BundleArchive.MaxPathBytes + 1);

        NativePacker.IsBundlePathSafe(maxPath).ShouldBeTrue();
        NativePacker.IsBundlePathSafe(tooLong).ShouldBeFalse();
    }

    [Fact]
    public void NativePacker_Obb1AndObr1_FormatAndOverlayHeaderFlags_RoundTripCleanly()
    {
        var rtDir = Path.Combine(_dir, "mini-rt");
        Directory.CreateDirectory(Path.Combine(rtDir, "host", "fxr", "10.0.1"));
        Directory.CreateDirectory(Path.Combine(rtDir, "shared", "Microsoft.NETCore.App", "10.0.1"));

        var compressible = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("OBFY-RUNTIME-PAYLOAD-0123456789\n", 128)));
        var tiny = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var empty = Array.Empty<byte>();
        var elfBytes = new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0 };

        File.WriteAllBytes(Path.Combine(rtDir, "host", "fxr", "10.0.1", "libhostfxr.so"), elfBytes);
        File.WriteAllBytes(Path.Combine(rtDir, "shared", "Microsoft.NETCore.App", "10.0.1", "core.txt"), compressible);
        File.WriteAllBytes(Path.Combine(rtDir, "shared", "Microsoft.NETCore.App", "10.0.1", "tiny.bin"), tiny);
        File.WriteAllBytes(Path.Combine(rtDir, "shared", "Microsoft.NETCore.App", "10.0.1", "empty.bin"), empty);

        using var archiveStream = new MemoryStream();
        NativePacker.WriteBundleArchiveFromDirectory(rtDir, "linux-x64", archiveStream, out var bundleLength, out var bundleSha256);

        var archive = archiveStream.ToArray();
        bundleLength.ShouldBe((ulong)archive.Length);
        SHA256.HashData(archive).ShouldBe(bundleSha256);

        BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(0, 4)).ShouldBe(NativePacker.BundleArchive.Magic);
        BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(4, 4)).ShouldBe(NativePacker.BundleArchive.Version);
        BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(8, 4)).ShouldBe(4u);
        BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(12, 4)).ShouldBe(0u);

        var pos = NativePacker.BundleArchive.HeaderSize;
        var parsed = new Dictionary<string, (ushort Mode, uint Method, byte[] Data)>(StringComparer.Ordinal);
        for (var i = 0; i < 4; i++)
        {
            var pathLen = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(pos, 2));
            var mode = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(pos + 2, 2));
            var uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(pos + 4, 4));
            var compSize = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(pos + 8, 4));
            var method = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(pos + 12, 4));
            pos += NativePacker.BundleArchive.EntryHeaderSize;

            var rel = Encoding.UTF8.GetString(archive, pos, pathLen);
            pos += pathLen;

            var rawComp = archive.AsSpan(pos, (int)compSize).ToArray();
            pos += (int)compSize;

            byte[] inflated;
            if (method == NativePacker.BundleArchive.MethodDeflate)
            {
                using var msIn = new MemoryStream(rawComp);
                using var ds = new DeflateStream(msIn, CompressionMode.Decompress);
                using var msOut = new MemoryStream();
                ds.CopyTo(msOut);
                inflated = msOut.ToArray();
                inflated.Length.ShouldBe((int)uncompSize);
            }
            else
            {
                method.ShouldBe(NativePacker.BundleArchive.MethodStored);
                compSize.ShouldBe(uncompSize);
                inflated = rawComp;
            }

            parsed[rel] = (mode, method, inflated);
        }

        pos.ShouldBe(archive.Length);
        parsed["host/fxr/10.0.1/libhostfxr.so"].Mode.ShouldBe((ushort)1);
        parsed["host/fxr/10.0.1/libhostfxr.so"].Data.ShouldBe(elfBytes);
        parsed["shared/Microsoft.NETCore.App/10.0.1/core.txt"].Method.ShouldBe(NativePacker.BundleArchive.MethodDeflate);
        parsed["shared/Microsoft.NETCore.App/10.0.1/core.txt"].Data.ShouldBe(compressible);
        parsed["shared/Microsoft.NETCore.App/10.0.1/tiny.bin"].Data.ShouldBe(tiny);
        parsed["shared/Microsoft.NETCore.App/10.0.1/empty.bin"].Method.ShouldBe(NativePacker.BundleArchive.MethodStored);
        parsed["shared/Microsoft.NETCore.App/10.0.1/empty.bin"].Data.ShouldBeEmpty();

        // Verify OBR1 prefix layout.
        var inner = new byte[] { 1, 2, 3, 4, 5 };
        var wrapped = NativePacker.PrependBundleRefHeader(inner, bundleLength, bundleSha256);
        wrapped.Length.ShouldBe(NativePacker.BundleRefHeader.Size + inner.Length);
        BinaryPrimitives.ReadUInt32LittleEndian(wrapped.AsSpan(0, 4)).ShouldBe(NativePacker.BundleRefHeader.Magic);
        BinaryPrimitives.ReadUInt32LittleEndian(wrapped.AsSpan(4, 4)).ShouldBe(NativePacker.BundleRefHeader.Version);
        BinaryPrimitives.ReadUInt64LittleEndian(wrapped.AsSpan(8, 8)).ShouldBe(bundleLength);
        wrapped.AsSpan(16, 32).ToArray().ShouldBe(bundleSha256);
        wrapped.AsSpan(48).ToArray().ShouldBe(inner);

        // Verify OverlayHeader validation requires FlagSelfContained when FlagSingleFileBundle is set.
        var nonce = new byte[NativePacker.OverlayHeader.NonceSize];
        var shareA = new byte[NativePacker.OverlayHeader.KeySize];
        var shareB = new byte[NativePacker.OverlayHeader.KeySize];
        var validFlags = NativePacker.OverlayHeader.FlagRequired |
                         NativePacker.OverlayHeader.FlagSelfContained |
                         NativePacker.OverlayHeader.FlagSingleFileBundle;
        var validHeader = NativePacker.BuildHeader(100u, nonce, shareA, shareB, 10u, flags: validFlags);
        NativePacker.IsValidHeader(validHeader, 0, NativePacker.OverlayHeader.Size + 100 + 500).ShouldBeTrue();

        var invalidFlags = NativePacker.OverlayHeader.FlagRequired | NativePacker.OverlayHeader.FlagSingleFileBundle;
        var invalidHeader = NativePacker.BuildHeader(100u, nonce, shareA, shareB, 10u, flags: invalidFlags);
        NativePacker.IsValidHeader(invalidHeader, 0, NativePacker.OverlayHeader.Size + 100 + 500).ShouldBeFalse();
    }

    [Fact]
    public async Task NativePacker_WinArm64_SupportsJitHookAndSingleFileBundle_WithoutAdjacentRuntime()
    {
        const string source = """
            public static class Program
            {
                public static int Main() => Compute(19);
                private static int Compute(int x) => (x * 3) + 5;
            }
            """;

        var inputDir = Path.Combine(_dir, "arm64-in");
        var outDir = Path.Combine(_dir, "arm64-out");
        var rtDir = Path.Combine(_dir, "arm64-rt");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Path.Combine(rtDir, "host", "fxr", "10.0.1"));
        Directory.CreateDirectory(Path.Combine(rtDir, "shared", "Microsoft.NETCore.App", "10.0.1"));
        File.WriteAllBytes(Path.Combine(rtDir, "host", "fxr", "10.0.1", "hostfxr.dll"), [0x4D, 0x5A, 1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(rtDir, "shared", "Microsoft.NETCore.App", "10.0.1", "coreclr.dll"), Encoding.ASCII.GetBytes("FAKE-ARM64-CORECLR-PAYLOAD-0123456789"));

        var input = CoreServicesTestSupport.CompileExe(inputDir, "Arm64BundleApp", source);
        var output = Path.Combine(outDir, "Arm64BundleApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-arm64";
        settings.Packing.SelfContained = true;
        settings.Packing.SingleFileBundle = true;
        settings.Packing.RuntimeRoot = rtDir;

        var keySfb = IncrementalCache.ComputeKey(input, settings);
        var nonSfbSettings = settings.Clone();
        nonSfbSettings.Packing.SingleFileBundle = false;
        IncrementalCache.ComputeKey(input, nonSfbSettings).ShouldNotBe(keySfb);

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(input, output, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsEncrypted.ShouldBeGreaterThan(0);

        File.Exists(output).ShouldBeTrue();
        File.Exists(NativePacker.RuntimeConfigPathFor(output)).ShouldBeTrue();
        Directory.Exists(Path.Combine(outDir, "runtime")).ShouldBeFalse("Single-file bundle must not stage an adjacent runtime/ folder.");
        NativePacker.LooksLikePackedHost(output).ShouldBeTrue();

        var packedBytes = File.ReadAllBytes(output);
        var overlayOff = FindOverlayOffset(packedBytes);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(packedBytes.AsSpan(overlayOff + NativePacker.OverlayHeader.FlagsOffset, 4));
        var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(packedBytes.AsSpan(overlayOff + NativePacker.OverlayHeader.PayloadLengthOffset, 4));

        (flags & NativePacker.OverlayHeader.FlagJitHook).ShouldBe(NativePacker.OverlayHeader.FlagJitHook);
        (flags & NativePacker.OverlayHeader.FlagSelfContained).ShouldBe(NativePacker.OverlayHeader.FlagSelfContained);
        (flags & NativePacker.OverlayHeader.FlagSingleFileBundle).ShouldBe(NativePacker.OverlayHeader.FlagSingleFileBundle);

        var bundleOff = overlayOff + NativePacker.OverlayHeader.Size + (int)payloadLen;
        packedBytes.Length.ShouldBeGreaterThan(bundleOff + NativePacker.BundleArchive.HeaderSize);
        BinaryPrimitives.ReadUInt32LittleEndian(packedBytes.AsSpan(bundleOff, 4)).ShouldBe(NativePacker.BundleArchive.Magic);
    }

    internal static int FindOverlayOffset(byte[] bytes)
    {
        for (var i = 0; i <= bytes.Length - NativePacker.OverlayHeader.Size; i++)
        {
            if (NativePacker.IsValidHeader(bytes.AsSpan(i, NativePacker.OverlayHeader.Size), i, bytes.Length))
                return i;
        }

        throw new InvalidOperationException("Overlay header not found.");
    }
}

[Trait("Category", "WindowsOnly")]
public sealed class Wave16NativeHostBundleAndJitHookE2ETests : IClassFixture<SelfContainedPublishFixture>, IDisposable
{
    private readonly SelfContainedPublishFixture _fixture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"obfy-wave16-e2e-{Guid.NewGuid():N}");

    public Wave16NativeHostBundleAndJitHookE2ETests(SelfContainedPublishFixture fixture)
    {
        _fixture = fixture;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
    }

    [Fact]
    public async Task LiveE2E_SingleFileBundle_ColdExtractAndWarmCacheHit_RunsWithoutRuntimeDir()
    {
        var outDir = Path.Combine(_dir, "out");
        var isolatedDir = Path.Combine(_dir, "isolated-run");
        var isolatedLocalAppData = Path.Combine(_dir, "localappdata");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(isolatedDir);
        Directory.CreateDirectory(isolatedLocalAppData);

        var packedExe = Path.Combine(outDir, $"{SelfContainedPublishFixture.AppName}.exe");
        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.Incremental.Enabled = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.SelfContained = true;
        settings.Packing.SingleFileBundle = true;
        settings.Packing.RuntimeRoot = _fixture.PublishDir;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.FromCache.ShouldBeFalse();

        // Must NOT stage an adjacent runtime/ directory.
        Directory.Exists(Path.Combine(outDir, "runtime")).ShouldBeFalse();

        // Incremental cache must hit cleanly even with zero runtime/ folder present.
        var cachedHit = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        cachedHit.Success.ShouldBeTrue(cachedHit.ErrorMessage);
        cachedHit.FromCache.ShouldBeTrue();

        // Copy ONLY the packed .exe + .runtimeconfig.json to an isolated folder.
        var isoExe = Path.Combine(isolatedDir, Path.GetFileName(packedExe));
        var srcRc = NativePacker.RuntimeConfigPathFor(packedExe);
        var isoRc = NativePacker.RuntimeConfigPathFor(isoExe);
        File.Copy(packedExe, isoExe);
        File.Copy(srcRc, isoRc);
        Directory.GetFileSystemEntries(isolatedDir).Length.ShouldBe(2);

        // Run #1: cold extract into isolatedLocalAppData\.dotnet-rt\rt\<hex16>
        var (exit1, stdout1, stderr1) = RunIsolated(isoExe, isolatedDir, isolatedLocalAppData, "cold", "extract");
        exit1.ShouldBe(0, $"Cold extract failed.\nSTDOUT:\n{stdout1}\nSTDERR:\n{stderr1}");
        stdout1.ShouldContain("MSG=SELF-CONTAINED-OK:30");
        stdout1.ShouldContain("ARGS=cold|extract");
        var rtCacheRoot = Path.Combine(isolatedLocalAppData, ".dotnet-rt", "rt");
        Directory.Exists(rtCacheRoot).ShouldBeTrue();
        var cacheSubdirs = Directory.GetDirectories(rtCacheRoot);
        cacheSubdirs.Length.ShouldBe(1);
        var cacheDir = cacheSubdirs[0];
        File.Exists(Path.Combine(cacheDir, ".ready")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(cacheDir, ".ready")).Length.ShouldBe(64);
        stdout1.ShouldContain(cacheDir, Case.Insensitive);

        var readyWriteTime = File.GetLastWriteTimeUtc(Path.Combine(cacheDir, ".ready"));

        // Run #2: warm cache hit (no re-extraction, same .ready timestamp)
        var (exit2, stdout2, stderr2) = RunIsolated(isoExe, isolatedDir, isolatedLocalAppData, "warm", "cache");
        exit2.ShouldBe(0, $"Warm cache run failed.\nSTDOUT:\n{stdout2}\nSTDERR:\n{stderr2}");
        stdout2.ShouldContain("MSG=SELF-CONTAINED-OK:30");
        stdout2.ShouldContain("ARGS=warm|cache");
        stdout2.ShouldContain(cacheDir, Case.Insensitive);
        File.GetLastWriteTimeUtc(Path.Combine(cacheDir, ".ready")).ShouldBe(readyWriteTime);
    }

    [Fact]
    public async Task LiveE2E_SingleFileBundle_TamperedTrailingBundle_FailsClosed()
    {
        var outDir = Path.Combine(_dir, "tamper-out");
        var tamperDir = Path.Combine(_dir, "tamper-run");
        var freshLocalAppData = Path.Combine(_dir, "tamper-localappdata");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(tamperDir);
        Directory.CreateDirectory(freshLocalAppData);

        var packedExe = Path.Combine(outDir, $"{SelfContainedPublishFixture.AppName}.exe");
        var settings = CoreServicesTestSupport.AllOff();
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.SelfContained = true;
        settings.Packing.SingleFileBundle = true;
        settings.Packing.RuntimeRoot = _fixture.PublishDir;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var tamperedExe = Path.Combine(tamperDir, Path.GetFileName(packedExe));
        File.Copy(packedExe, tamperedExe);
        File.Copy(NativePacker.RuntimeConfigPathFor(packedExe), NativePacker.RuntimeConfigPathFor(tamperedExe));

        // Flip 1 byte inside the trailing OBB1 archive (well past the AES-256-GCM ciphertext).
        var bytes = File.ReadAllBytes(tamperedExe);
        var overlayOff = Wave16NativeHostBundleAndJitHookUnitTests.FindOverlayOffset(bytes);
        var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(overlayOff + NativePacker.OverlayHeader.PayloadLengthOffset, 4));
        var bundleOff = overlayOff + NativePacker.OverlayHeader.Size + (int)payloadLen;
        var flipIndex = bundleOff + Math.Min(64, bytes.Length - bundleOff - 1);
        bytes[flipIndex] ^= 0x01;
        File.WriteAllBytes(tamperedExe, bytes);

        var (exitCode, stdout, stderr) = RunIsolated(tamperedExe, tamperDir, freshLocalAppData, "should-fail");
        exitCode.ShouldNotBe(0, $"Tampered single-file bundle should fail closed.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        stdout.ShouldNotContain("SELF-CONTAINED-OK");
        Directory.GetFiles(freshLocalAppData, ".ready", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Fact]
    public async Task LiveE2E_SingleFileBundle_CombinedWithJitHookAndAntiTamper_RunsCleanly()
    {
        var outDir = Path.Combine(_dir, "combo-out");
        var isolatedDir = Path.Combine(_dir, "combo-run");
        var freshLocalAppData = Path.Combine(_dir, "combo-localappdata");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(isolatedDir);
        Directory.CreateDirectory(freshLocalAppData);

        var packedExe = Path.Combine(outDir, $"{SelfContainedPublishFixture.AppName}.exe");
        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.Protection.MethodEncryption = true;
        settings.Protection.JitHookMethodEncryption = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.SelfContained = true;
        settings.Packing.SingleFileBundle = true;
        settings.Packing.RuntimeRoot = _fixture.PublishDir;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(_fixture.AppDllPath, packedExe, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsEncrypted.ShouldBeGreaterThan(0);
        Directory.Exists(Path.Combine(outDir, "runtime")).ShouldBeFalse();

        var packedBytes = File.ReadAllBytes(packedExe);
        var overlayOff = Wave16NativeHostBundleAndJitHookUnitTests.FindOverlayOffset(packedBytes);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(packedBytes.AsSpan(overlayOff + NativePacker.OverlayHeader.FlagsOffset, 4));
        (flags & NativePacker.OverlayHeader.FlagSelfContained).ShouldBe(NativePacker.OverlayHeader.FlagSelfContained);
        (flags & NativePacker.OverlayHeader.FlagSingleFileBundle).ShouldBe(NativePacker.OverlayHeader.FlagSingleFileBundle);
        (flags & NativePacker.OverlayHeader.FlagJitHook).ShouldBe(NativePacker.OverlayHeader.FlagJitHook);

        var isoExe = Path.Combine(isolatedDir, Path.GetFileName(packedExe));
        File.Copy(packedExe, isoExe);
        File.Copy(NativePacker.RuntimeConfigPathFor(packedExe), NativePacker.RuntimeConfigPathFor(isoExe));

        var (exitCode, stdout, stderr) = RunIsolated(isoExe, isolatedDir, freshLocalAppData, "jit", "bundle");
        exitCode.ShouldBe(0, $"Combined single-file + JIT-hook run failed.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        stdout.ShouldContain("MSG=SELF-CONTAINED-OK:30");
        stdout.ShouldContain("ARGS=jit|bundle");
        stdout.ShouldContain(Path.Combine(freshLocalAppData, ".dotnet-rt", "rt"), Case.Insensitive);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunIsolated(
        string exePath,
        string workingDirectory,
        string localAppData,
        params string[] args)
    {
        var hostileRoot = Path.Combine(workingDirectory, "nonexistent-dotnet-root");
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        psi.Environment["LOCALAPPDATA"] = localAppData;
        psi.Environment["DOTNET_ROOT"] = hostileRoot;
        psi.Environment["DOTNET_ROOT_X64"] = hostileRoot;
        psi.Environment["DOTNET_ROOT_ARM64"] = hostileRoot;
        psi.Environment["DOTNET_ROOT_X86"] = hostileRoot;
        psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "1";

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(120_000).ShouldBeTrue($"Timed out running {exePath}");
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }
}
