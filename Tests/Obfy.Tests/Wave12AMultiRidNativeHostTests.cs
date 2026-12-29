using System.Buffers.Binary;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Models;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public sealed class Wave12AMultiRidNativeHostTests : IDisposable
{
    private delegate void ObfyPackedSetArgsDelegate(int argc, IntPtr argv);
    private delegate int ObfyPackedRunDelegate(IntPtr payload, int length, IntPtr hostDigest, int hostDigestLen);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"obfy-wave12a-{Guid.NewGuid():N}");

    public Wave12AMultiRidNativeHostTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
    }

    [Fact]
    public void WinArm64EmbeddedHost_HasValidPeArm64_NoClr_SingleSentinel_EncryptedBootstrap_NoSensitiveStrings_AndNoTempFiles()
    {
        using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(NativePacker.EmbeddedWinArm64Name);
        stream.ShouldNotBeNull($"Missing embedded resource {NativePacker.EmbeddedWinArm64Name}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var exe = ms.ToArray();

        using (var pe = new PEReader(new MemoryStream(exe, writable: false)))
        {
            pe.PEHeaders.CoffHeader.Machine.ShouldBe(Machine.Arm64);
            pe.PEHeaders.PEHeader.ShouldNotBeNull();
            pe.PEHeaders.PEHeader!.Magic.ShouldBe(PEMagic.PE32Plus);
            pe.PEHeaders.PEHeader.CorHeaderTableDirectory.Size.ShouldBe(0);
        }

        CountOccurrences(exe, NativePacker.Sentinel).ShouldBe(1, "ARM64 native host must contain exactly one OBPYOVL1 sentinel.");

        TryLocateBootstrapRcDataResource(exe, out var bootstrapOffset, out var bootstrapSize).ShouldBeTrue(
            "Obfy.NativeHost.win-arm64.exe must contain BOOTSTRAP RCDATA resource.");
        bootstrapSize.ShouldBeGreaterThan(28);
        var isMz = exe[bootstrapOffset] == (byte)'M' && exe[bootstrapOffset + 1] == (byte)'Z';
        isMz.ShouldBeFalse("BOOTSTRAP RCDATA resource must be encrypted.");

        string[] forbidden =
        [
            "Obfy.PackedBootstrap",
            "MethodImageDecryptor",
            "ObfyPackedRun",
            "ObfyPackedSetArgs",
            "Obfy.Runtime.PackedBootstrap",
            "Obfy.PackedHostDigest",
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

        foreach (var text in forbidden)
        {
            exe.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text))
                .ShouldBe(-1, $"UTF-8 '{text}' must not appear in Obfy.NativeHost.win-arm64.exe");
            exe.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text))
                .ShouldBe(-1, $"UTF-16LE '{text}' must not appear in Obfy.NativeHost.win-arm64.exe");
        }

        using (var x64Stream = typeof(NativePacker).Assembly.GetManifestResourceStream(NativePacker.EmbeddedName))
        {
            x64Stream.ShouldNotBeNull($"Missing embedded resource {NativePacker.EmbeddedName}");
            using var x64Ms = new MemoryStream();
            x64Stream.CopyTo(x64Ms);
            var x64Exe = x64Ms.ToArray();
            x64Exe.AsSpan().IndexOf(Encoding.UTF8.GetBytes("ObfyPackedSetArgs"))
                .ShouldBe(-1, "UTF-8 'ObfyPackedSetArgs' must not appear in Obfy.NativeHost.exe");
            x64Exe.AsSpan().IndexOf(Encoding.Unicode.GetBytes("ObfyPackedSetArgs"))
                .ShouldBe(-1, "UTF-16LE 'ObfyPackedSetArgs' must not appear in Obfy.NativeHost.exe");
        }

        var nativeHostDir = Path.Combine(RepoRoot(), "Src", "Obfy.NativeHost");
        File.ReadAllText(Path.Combine(nativeHostDir, "host_posix.c"))
            .ShouldNotContain("ObfyPackedSetArgs", customMessage: "host_posix.c must stack-decode ObfyPackedSetArgs");
        foreach (var cFile in new[] { "host.c", "host_core.h", "host_core.c", "host_posix.c" })
        {
            File.ReadAllText(Path.Combine(nativeHostDir, cFile))
                .ShouldNotContain("FILE_SHARE_WRITE", customMessage: $"{cFile} must never use FILE_SHARE_WRITE");
        }

        foreach (var leftover in new[]
        {
            "host.obj", "host_core.obj", "host.res", "host.lib", "host.exp",
            "host.bootstrap.bin", "host.generated.h", "host.generated.rc"
        })
        {
            File.Exists(Path.Combine(nativeHostDir, leftover))
                .ShouldBeFalse($"Leftover intermediate file found: {leftover}");
        }
    }

    [Fact]
    public void NativePacker_WinArm64_ProducesValidPackedExecutableWithDecryptableOverlay()
    {
        var input = CoreServicesTestSupport.CompileExe(
            _dir,
            "Arm64App",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 7; }
            """);
        var output = Path.Combine(_dir, "Arm64App.packed.exe");
        File.Copy(input, output);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "win-arm64" }
        };

        var packedPath = NativePacker.Pack(output, settings, input);
        packedPath.ShouldBe(output);
        NativePacker.LooksLikePackedHost(packedPath).ShouldBeTrue();

        var packed = File.ReadAllBytes(packedPath);
        using (var pe = new PEReader(new MemoryStream(packed, writable: false)))
        {
            pe.PEHeaders.CoffHeader.Machine.ShouldBe(Machine.Arm64);
        }

        var overlayOffset = FindOverlayOffset(packed);
        overlayOffset.ShouldBeGreaterThan(0);
        var plain = DecryptAndVerifyOverlay(packed, overlayOffset);
        plain[0].ShouldBe((byte)'M');
        plain[1].ShouldBe((byte)'Z');
    }

    [Fact]
    public void NativePacker_SyntheticElf64_BindsTextAndRodata_IgnoresSentinel_OutputsExtensionless_AndDecrypts()
    {
        var stubPath = Path.Combine(_dir, "stub.linux-x64");
        var stub = BuildSyntheticElf64(out var textOff, out var rodataOff, out var sentinelOff);
        File.WriteAllBytes(stubPath, stub);

        var origHash = NativePacker.ComputeHostBindingHash(stub);

        var patchedSentinel = (byte[])stub.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(patchedSentinel.AsSpan(sentinelOff), (ulong)stub.Length);
        NativePacker.ComputeHostBindingHash(patchedSentinel).ShouldBe(origHash);

        var tamperedText = (byte[])stub.Clone();
        tamperedText[textOff] ^= 0xFF;
        NativePacker.ComputeHostBindingHash(tamperedText).ShouldNotBe(origHash);

        var tamperedRodata = (byte[])stub.Clone();
        tamperedRodata[rodataOff] ^= 0xFF;
        NativePacker.ComputeHostBindingHash(tamperedRodata).ShouldNotBe(origHash);

        var input = CoreServicesTestSupport.CompileExe(
            _dir,
            "LinuxApp",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);
        var stagedDll = Path.Combine(_dir, "LinuxApp.dll");
        File.Copy(input, stagedDll);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "linux-x64", HostPath = stubPath }
        };
        var warnings = new List<string>();
        var packedPath = PackingApplicator.Pack(stagedDll, settings, input, warnings);

        packedPath.ShouldBe(Path.Combine(_dir, "LinuxApp"));
        File.Exists(packedPath).ShouldBeTrue();
        File.Exists(stagedDll).ShouldBeFalse();
        File.Exists(NativePacker.RuntimeConfigPathFor(packedPath)).ShouldBeTrue();
        NativePacker.LooksLikePackedHost(packedPath).ShouldBeTrue();

        if (OperatingSystem.IsWindows())
            warnings.ShouldContain(w => w.Contains("chmod +x", StringComparison.Ordinal));

        var packed = File.ReadAllBytes(packedPath);
        BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(sentinelOff)).ShouldBe((ulong)stub.Length);
        var plain = DecryptAndVerifyOverlay(packed, stub.Length);
        plain[0].ShouldBe((byte)'M');
        plain[1].ShouldBe((byte)'Z');
    }

    [Fact]
    public void NativePacker_SyntheticMachO64_BindsTextAndConst_IgnoresSentinel_OutputsExtensionless_AndDecrypts()
    {
        var stubPath = Path.Combine(_dir, "stub.osx-arm64");
        var stub = BuildSyntheticMachO64(out var textOff, out var constOff, out var sentinelOff);
        File.WriteAllBytes(stubPath, stub);

        var origHash = NativePacker.ComputeHostBindingHash(stub);

        var patchedSentinel = (byte[])stub.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(patchedSentinel.AsSpan(sentinelOff), (ulong)stub.Length);
        NativePacker.ComputeHostBindingHash(patchedSentinel).ShouldBe(origHash);

        var tamperedText = (byte[])stub.Clone();
        tamperedText[textOff] ^= 0xFF;
        NativePacker.ComputeHostBindingHash(tamperedText).ShouldNotBe(origHash);

        var tamperedConst = (byte[])stub.Clone();
        tamperedConst[constOff] ^= 0xFF;
        NativePacker.ComputeHostBindingHash(tamperedConst).ShouldNotBe(origHash);

        var input = CoreServicesTestSupport.CompileExe(
            _dir,
            "MacApp",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);
        var stagedDll = Path.Combine(_dir, "MacApp.dll");
        File.Copy(input, stagedDll);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "osx-arm64", HostPath = stubPath }
        };
        var warnings = new List<string>();
        var packedPath = PackingApplicator.Pack(stagedDll, settings, input, warnings);

        packedPath.ShouldBe(Path.Combine(_dir, "MacApp"));
        File.Exists(packedPath).ShouldBeTrue();
        File.Exists(stagedDll).ShouldBeFalse();
        File.Exists(NativePacker.RuntimeConfigPathFor(packedPath)).ShouldBeTrue();
        NativePacker.LooksLikePackedHost(packedPath).ShouldBeTrue();

        if (OperatingSystem.IsWindows())
        {
            warnings.ShouldContain(w => w.Contains("chmod +x", StringComparison.Ordinal)
                                        && w.Contains("codesign", StringComparison.Ordinal));
        }

        var packed = File.ReadAllBytes(packedPath);
        BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(sentinelOff)).ShouldBe((ulong)stub.Length);
        var plain = DecryptAndVerifyOverlay(packed, stub.Length);
        plain[0].ShouldBe((byte)'M');
        plain[1].ShouldBe((byte)'Z');
    }

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("osx-arm64")]
    public void NativePacker_MissingPosixHostWithoutOverride_ThrowsActionableInvalidOperationException(string rid)
    {
        var previousEnv = Environment.GetEnvironmentVariable(NativePacker.HostPathEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(NativePacker.HostPathEnvironmentVariable, null);

            if (typeof(NativePacker).Assembly.GetManifestResourceStream(NativePacker.EmbeddedNameForRid(rid)) is not null)
                return;

            var ex = Should.Throw<InvalidOperationException>(() => NativePacker.LoadStub(rid, hostPath: null));
            ex.Message.ShouldContain($"build.sh --rid {rid}");
            ex.Message.ShouldContain("packing.hostPath");
            ex.Message.ShouldContain(NativePacker.HostPathEnvironmentVariable);
        }
        finally
        {
            Environment.SetEnvironmentVariable(NativePacker.HostPathEnvironmentVariable, previousEnv);
        }
    }

    [Theory]
    [InlineData("win-x64", true, false, true)]
    [InlineData("win-arm64", true, false, false)]
    [InlineData("linux-x64", true, false, false)]
    [InlineData("osx-arm64", true, false, false)]
    [InlineData("portable", false, true, false)]
    public void ObfySettings_PackingProperties_ValidateCloneAndPresetReset(
        string rid,
        bool expectedIsNative,
        bool expectedIsPortable,
        bool expectedIsWin64)
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Standard,
            Packing = { Enabled = true, Rid = rid, HostPath = @"C:\custom\host.bin" }
        };

        settings.Validate();
        settings.Packing.IsNative.ShouldBe(expectedIsNative);
        settings.Packing.IsPortable.ShouldBe(expectedIsPortable);
        settings.Packing.IsNativeWin64.ShouldBe(expectedIsWin64);

        ObfyConfigLoader.DiffersFromPreset(settings).ShouldBeTrue();

        var clone = settings.Clone();
        clone.Packing.Rid.ShouldBe(rid);
        clone.Packing.HostPath.ShouldBe(@"C:\custom\host.bin");

        clone.ApplyLevel();
        clone.Packing.Enabled.ShouldBeFalse();
        clone.Packing.HostPath.ShouldBeNull();

        var hostPathOnly = new ObfySettings
        {
            Level = ObfuscationLevel.Standard,
            Packing = { Enabled = false, Rid = "win-x64", HostPath = @"C:\custom\host.bin" }
        };
        ObfyConfigLoader.DiffersFromPreset(hostPathOnly).ShouldBeTrue();
    }

    [Fact]
    public void ObfySettings_UnknownPackingRid_FailsValidation()
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "freebsd-x64" }
        };

        settings.Packing.IsNative.ShouldBeFalse();
        settings.Packing.IsPortable.ShouldBeFalse();
        Should.Throw<ValidationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    [InlineData("linux-x64")]
    [InlineData("osx-arm64")]
    public void RuntimeProfileGating_JitHookMethodEncryption_AllowedOnAllNativeRids(string rid)
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Protection = { MethodEncryption = true, JitHookMethodEncryption = true },
            Packing = { Enabled = true, Rid = rid }
        };
        var warnings = new List<string>();

        RuntimeProfileGating.Apply(settings, warnings);

        settings.Protection.MethodEncryption.ShouldBeTrue();
        settings.Protection.JitHookMethodEncryption.ShouldBeTrue();
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public void RuntimeProfileGating_JitHookMethodEncryption_FallsBackOnPortable()
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Protection = { MethodEncryption = true, JitHookMethodEncryption = true },
            Packing = { Enabled = true, Rid = "portable" }
        };
        var warnings = new List<string>();

        RuntimeProfileGating.Apply(settings, warnings);

        settings.Protection.MethodEncryption.ShouldBeTrue();
        settings.Protection.JitHookMethodEncryption.ShouldBeFalse();
        warnings.ShouldContain(w => w.Contains("requires native packing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PackedBootstrap_NativeRidAndCandidateNames_CoverWindowsLinuxAndMacOs()
    {
        var alc = new AssemblyLoadContext($"wave12a-bs-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var bootstrap = CompileBootstrap(alc);
            var type = bootstrap.GetType("Obfy.Runtime.PackedBootstrap")!;

            var currentRid = (string)type.GetMethod("CurrentNativeRid", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, null)!;
            currentRid.ShouldMatch("^(win|linux|osx)-(x64|arm64|x86|arm)$");

            var candidatesMethod = type.GetMethod(
                "GetUnmanagedCandidateNamesForPlatform",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

            var win = (IReadOnlyList<string>)candidatesMethod.Invoke(null, ["sqlite3", true, false, false])!;
            win.ShouldBe(["sqlite3", "sqlite3.dll"]);

            var linux = (IReadOnlyList<string>)candidatesMethod.Invoke(null, ["sqlite3", false, true, false])!;
            linux.ShouldBe(["sqlite3", "sqlite3.so", "libsqlite3", "libsqlite3.so"]);

            var mac = (IReadOnlyList<string>)candidatesMethod.Invoke(null, ["sqlite3", false, false, true])!;
            mac.ShouldBe(["sqlite3", "sqlite3.dylib", "libsqlite3", "libsqlite3.dylib"]);

            var linuxSub = (IReadOnlyList<string>)candidatesMethod.Invoke(null, ["sub/foo", false, true, false])!;
            linuxSub.ShouldContain(Path.Combine("sub", "libfoo.so"));
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void NativePacker_SyntheticMachO64WithLinkEditAndCodeSignature_StripsSig_ExtendsLinkEdit_AndDecrypts()
    {
        var stubPath = Path.Combine(_dir, "stub-signed.osx-arm64");
        var stub = BuildSyntheticMachO64WithLinkEditAndSig(
            out var origNcmds,
            out var origSizeOfCmds,
            out var sentinelOff,
            out var linkEditFileOff,
            out var sigDataOff,
            out var uuidBytes);
        File.WriteAllBytes(stubPath, stub);

        var origBindingHash = NativePacker.ComputeHostBindingHash(stub);

        var input = CoreServicesTestSupport.CompileExe(
            _dir,
            "SignedMacApp",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);
        var stagedDll = Path.Combine(_dir, "SignedMacApp.dll");
        File.Copy(input, stagedDll);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "osx-arm64", HostPath = stubPath }
        };
        var packedPath = PackingApplicator.Pack(stagedDll, settings, input, new List<string>());
        var packed = File.ReadAllBytes(packedPath);

        var ncmds = BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(16));
        var sizeofcmds = BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(20));
        ncmds.ShouldBe(origNcmds - 1u);
        sizeofcmds.ShouldBe(origSizeOfCmds - 16u);

        // Freed trailing 16 bytes of the original load-command region must be zeroed.
        var origCmdsEnd = 32 + (int)origSizeOfCmds;
        packed.AsSpan(origCmdsEnd - 16, 16).ToArray().ShouldAllBe(b => b == 0);

        // Walk load commands: LC_CODE_SIGNATURE must be gone, LC_UUID must remain intact, and __LINKEDIT must cover EOF.
        var consumed = 0u;
        var sawCodeSig = false;
        var sawUuid = false;
        ulong actualLinkEditFileOff = 0;
        ulong actualLinkEditFileSize = 0;
        ulong actualLinkEditVmSize = 0;
        for (uint i = 0; i < ncmds; i++)
        {
            var off = 32 + (int)consumed;
            var cmd = BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(off));
            var cmdSize = BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(off + 4));
            if (cmd == 0x1Du)
                sawCodeSig = true;
            else if (cmd == 0x1Bu)
            {
                sawUuid = true;
                packed.AsSpan(off + 8, 16).ToArray().ShouldBe(uuidBytes);
            }
            else if (cmd == 0x19u && packed.AsSpan(off + 8, 11).SequenceEqual("__LINKEDIT\0"u8))
            {
                actualLinkEditVmSize = BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(off + 32));
                actualLinkEditFileOff = BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(off + 40));
                actualLinkEditFileSize = BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(off + 48));
            }
            consumed += cmdSize;
        }

        sawCodeSig.ShouldBeFalse();
        sawUuid.ShouldBeTrue();
        actualLinkEditFileOff.ShouldBe((ulong)linkEditFileOff);
        (actualLinkEditFileOff + actualLinkEditFileSize).ShouldBe((ulong)packed.Length);
        (actualLinkEditVmSize % 0x4000UL).ShouldBe(0UL);
        actualLinkEditVmSize.ShouldBeGreaterThanOrEqualTo(actualLinkEditFileSize);

        // Overlay must start where the stripped code signature began.
        BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(sentinelOff)).ShouldBe((ulong)sigDataOff);
        NativePacker.ComputeHostBindingHash(packed.AsSpan(0, sigDataOff)).ShouldBe(origBindingHash);
        NativePacker.LooksLikePackedHost(packedPath).ShouldBeTrue();

        var plain = DecryptAndVerifyOverlay(packed, sigDataOff);
        plain[0].ShouldBe((byte)'M');
        plain[1].ShouldBe((byte)'Z');
    }

    [Fact]
    public void PackedBootstrap_ObfyPackedSetArgs_MarshalsUtf8ArgsAndHandlesEmptyOrNull()
    {
        var alc = new AssemblyLoadContext($"wave12a-args-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var bootstrap = CompileBootstrap(alc);
            var type = bootstrap.GetType("Obfy.Runtime.PackedBootstrap")!;

            var runMethod = type.GetMethod("ObfyPackedRun", BindingFlags.Public | BindingFlags.Static)!;
            runMethod.GetParameters().Select(p => p.ParameterType).ShouldBe([typeof(IntPtr), typeof(int), typeof(IntPtr), typeof(int)]);
            var run = Marshal.GetDelegateForFunctionPointer<ObfyPackedRunDelegate>(runMethod.MethodHandle.GetFunctionPointer());

            var setArgsMethod = type.GetMethod("ObfyPackedSetArgs", BindingFlags.Public | BindingFlags.Static)!;
            var setArgsAttr = setArgsMethod.GetCustomAttribute<UnmanagedCallersOnlyAttribute>();
            setArgsAttr.ShouldNotBeNull();
            setArgsAttr!.EntryPoint.ShouldBe("ObfyPackedSetArgs");
            var setArgs = Marshal.GetDelegateForFunctionPointer<ObfyPackedSetArgsDelegate>(setArgsMethod.MethodHandle.GetFunctionPointer());
            var argsField = type.GetField("s_posixArgs", BindingFlags.NonPublic | BindingFlags.Static)!;

            var strings = new[] { "/opt/app/MyApp", "--flag", "caf\u00E9", "" };
            var utf8Ptrs = strings.Select(s => Marshal.StringToCoTaskMemUTF8(s)).ToArray();
            var argv = Marshal.AllocCoTaskMem(utf8Ptrs.Length * IntPtr.Size);
            try
            {
                for (var i = 0; i < utf8Ptrs.Length; i++)
                    Marshal.WriteIntPtr(argv, i * IntPtr.Size, utf8Ptrs[i]);

                setArgs(utf8Ptrs.Length, argv);
                ((string[]?)argsField.GetValue(null)).ShouldBe(["--flag", "caf\u00E9", ""]);

                // Calling ObfyPackedRun (even on invalid payload) must clear s_posixArgs.
                run(IntPtr.Zero, 0, IntPtr.Zero, 0).ShouldBe(1);
                argsField.GetValue(null).ShouldBeNull();

                // argc <= 1 and null argv must yield an empty array.
                setArgs(1, argv);
                ((string[]?)argsField.GetValue(null)).ShouldBeEmpty();

                setArgs(0, IntPtr.Zero);
                ((string[]?)argsField.GetValue(null)).ShouldBeEmpty();

                setArgs(3, IntPtr.Zero);
                ((string[]?)argsField.GetValue(null)).ShouldBeEmpty();
            }
            finally
            {
                Marshal.FreeCoTaskMem(argv);
                foreach (var ptr in utf8Ptrs)
                    Marshal.FreeCoTaskMem(ptr);
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    [Theory]
    [InlineData("MyCompany.App.dll", "MyCompany.App.runtimeconfig.json")]
    [InlineData("MyCompany.App.DLL", "MyCompany.App.runtimeconfig.json")]
    [InlineData("MyCompany.App", "MyCompany.App.runtimeconfig.json")]
    [InlineData("MyCompany.Api.exe", "MyCompany.Api.runtimeconfig.json")]
    [InlineData("App.obf.exe", "App.obf.runtimeconfig.json")]
    public void NativePacker_RuntimeConfigPathFor_OnlyStripsDllOrExe(string input, string expected)
    {
        NativePacker.RuntimeConfigPathFor(input).ShouldBe(expected);
    }

    [Fact]
    public void NativePacker_DottedPosixAssemblies_ProduceDistinctRuntimeConfigs()
    {
        var stubPath = Path.Combine(_dir, "stub-dotted.linux-x64");
        File.WriteAllBytes(stubPath, BuildSyntheticElf64(out _, out _, out _));

        var apiInput = CoreServicesTestSupport.CompileExe(
            _dir,
            "MyCompany.Api",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);
        var workerInput = CoreServicesTestSupport.CompileExe(
            _dir,
            "MyCompany.Worker",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);

        var apiStaged = Path.Combine(_dir, "MyCompany.Api.dll");
        var workerStaged = Path.Combine(_dir, "MyCompany.Worker.dll");
        File.Copy(apiInput, apiStaged);
        File.Copy(workerInput, workerStaged);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Packing = { Enabled = true, Rid = "linux-x64", HostPath = stubPath }
        };

        var apiPacked = PackingApplicator.Pack(apiStaged, settings, apiInput, new List<string>());
        var workerPacked = PackingApplicator.Pack(workerStaged, settings, workerInput, new List<string>());

        apiPacked.ShouldBe(Path.Combine(_dir, "MyCompany.Api"));
        workerPacked.ShouldBe(Path.Combine(_dir, "MyCompany.Worker"));
        File.Exists(Path.Combine(_dir, "MyCompany.Api.runtimeconfig.json")).ShouldBeTrue();
        File.Exists(Path.Combine(_dir, "MyCompany.Worker.runtimeconfig.json")).ShouldBeTrue();
        File.Exists(Path.Combine(_dir, "MyCompany.runtimeconfig.json")).ShouldBeFalse();

        // SidecarPaths applies OutputPathFor once before RuntimeConfigPathFor, matching NativePacker.Pack and host_posix.c.
        PackingApplicator.SidecarPaths(Path.Combine(_dir, "MyApp.dll.dll"), settings.Packing)
            .ShouldBe([Path.Combine(_dir, "MyApp.runtimeconfig.json")]);
        PackingApplicator.SidecarPaths(Path.Combine(_dir, "MyApp.dll.dll.dll"), settings.Packing)
            .ShouldBe([Path.Combine(_dir, "MyApp.dll.runtimeconfig.json")]);
    }

    [Fact]
    public void IncrementalCache_ComputeKeyAndMergeKey_InvalidateWhenCustomHostOrEnvHostChanges()
    {
        var inputA = CoreServicesTestSupport.CompileExe(
            _dir,
            "CacheAppA",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Program { public static int Main() => 0; }
            """);
        var inputB = CoreServicesTestSupport.CompileExe(
            _dir,
            "CacheAppB",
            """
            [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
            public static class Helper { public static int Value() => 42; public static int Main() => Value(); }
            """);
        var hostFile = Path.Combine(_dir, "custom-host.bin");
        var previousEnv = Environment.GetEnvironmentVariable(NativePacker.HostPathEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(NativePacker.HostPathEnvironmentVariable, null);
            File.WriteAllBytes(hostFile, [1, 2, 3, 4]);

            var explicitSettings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                Packing = { Enabled = true, Rid = "linux-x64", HostPath = hostFile }
            };
            var key1 = IncrementalCache.ComputeKey(inputA, explicitSettings);
            var mergeKey1 = IncrementalCache.ComputeMergeKey([inputA, inputB], explicitSettings);

            File.WriteAllBytes(hostFile, [1, 2, 3, 5]);
            var key2 = IncrementalCache.ComputeKey(inputA, explicitSettings);
            var mergeKey2 = IncrementalCache.ComputeMergeKey([inputA, inputB], explicitSettings);
            key2.ShouldNotBe(key1);
            mergeKey2.ShouldNotBe(mergeKey1);

            var envSettings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                Packing = { Enabled = true, Rid = "linux-x64" }
            };
            var envUnsetKey = IncrementalCache.ComputeKey(inputA, envSettings);
            var envUnsetMergeKey = IncrementalCache.ComputeMergeKey([inputA, inputB], envSettings);

            Environment.SetEnvironmentVariable(NativePacker.HostPathEnvironmentVariable, hostFile);
            var envKey1 = IncrementalCache.ComputeKey(inputA, envSettings);
            var envMergeKey1 = IncrementalCache.ComputeMergeKey([inputA, inputB], envSettings);
            envKey1.ShouldNotBe(envUnsetKey);
            envMergeKey1.ShouldNotBe(envUnsetMergeKey);

            File.WriteAllBytes(hostFile, [9, 8, 7, 6]);
            var envKey2 = IncrementalCache.ComputeKey(inputA, envSettings);
            var envMergeKey2 = IncrementalCache.ComputeMergeKey([inputA, inputB], envSettings);
            envKey2.ShouldNotBe(envKey1);
            envMergeKey2.ShouldNotBe(envMergeKey1);
        }
        finally
        {
            Environment.SetEnvironmentVariable(NativePacker.HostPathEnvironmentVariable, previousEnv);
        }
    }

    private static byte[] DecryptAndVerifyOverlay(byte[] packed, int overlayOffset)
    {
        var header = packed.AsSpan(overlayOffset, NativePacker.OverlayHeader.Size);
        BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.VersionOffset..])
            .ShouldBe(NativePacker.OverlayHeader.Version);
        var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.PayloadLengthOffset..]);
        var bindingHash = NativePacker.ComputeHostBindingHash(packed.AsSpan(0, overlayOffset));
        var key = NativePacker.ReconstructKey(header, bindingHash);
        var plain = new byte[payloadLen];
        using var aes = new AesGcm(key, NativePacker.OverlayHeader.TagSize);
        aes.Decrypt(
            header.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize),
            packed.AsSpan(overlayOffset + NativePacker.OverlayHeader.Size, payloadLen),
            header.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize),
            plain,
            header.Slice(0, NativePacker.OverlayHeader.AadSize));
        return plain;
    }

    private static int FindOverlayOffset(byte[] packed)
    {
        for (var i = 0; i <= packed.Length - NativePacker.OverlayHeader.Size; i++)
        {
            if (packed.AsSpan(i, NativePacker.Magic.Length).SequenceEqual(NativePacker.Magic) &&
                NativePacker.IsValidHeader(packed.AsSpan(i, NativePacker.OverlayHeader.Size), i, packed.Length))
            {
                return i;
            }
        }

        return -1;
    }

    private static int CountOccurrences(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        var count = 0;
        var pos = 0;
        while (pos <= haystack.Length - needle.Length)
        {
            var rel = haystack[pos..].IndexOf(needle);
            if (rel < 0)
                break;
            count++;
            pos += rel + 1;
        }
        return count;
    }

    private static byte[] BuildSyntheticElf64(out int textOff, out int rodataOff, out int sentinelOff)
    {
        // Layout:
        //   0x000..0x03F: Elf64_Ehdr (64B)
        //   0x040..0x05F: .text (32B)
        //   0x060..0x07F: .rodata (32B)
        //   0x080..0x08F: .data (16B, holds OBPYOVL1 sentinel at 0x080)
        //   0x090..0x0AF: .shstrtab
        //   0x0B0..0x1EF: 5 section headers (null, .text, .rodata, .data, .shstrtab)
        textOff = 0x040;
        rodataOff = 0x060;
        sentinelOff = 0x080;
        const int strtabOff = 0x090;
        const int shoff = 0x0B0;

        var shstrtab = "\0.text\0.rodata\0.data\0.shstrtab\0"u8;
        var image = new byte[shoff + 5 * 64];

        // ELF64 header
        image[0] = 0x7F;
        image[1] = (byte)'E';
        image[2] = (byte)'L';
        image[3] = (byte)'F';
        image[4] = 2; // ELFCLASS64
        image[5] = 1; // ELFDATA2LSB
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(16), 2); // ET_EXEC
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(18), 62); // EM_X86_64
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(40), shoff);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(52), 64); // e_ehsize
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(58), 64); // e_shentsize
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(60), 5);  // e_shnum
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(62), 4);  // e_shstrndx

        for (var i = 0; i < 32; i++)
        {
            image[textOff + i] = (byte)(0x10 + i);
            image[rodataOff + i] = (byte)(0x50 + i);
        }
        NativePacker.Sentinel.CopyTo(image.AsSpan(sentinelOff));
        shstrtab.CopyTo(image.AsSpan(strtabOff));

        static void WriteShdr(byte[] buf, int idx, uint nameOff, uint type, ulong off, ulong size)
        {
            var s = shoff + idx * 64;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(s), nameOff);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(s + 4), type);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(s + 24), off);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(s + 32), size);
        }

        WriteShdr(image, 1, 1, 1, (ulong)textOff, 32);                 // .text
        WriteShdr(image, 2, 7, 1, (ulong)rodataOff, 32);               // .rodata
        WriteShdr(image, 3, 15, 1, (ulong)sentinelOff, 16);            // .data
        WriteShdr(image, 4, 21, 3, strtabOff, (ulong)shstrtab.Length); // .shstrtab
        return image;
    }

    private static byte[] BuildSyntheticMachO64(out int textOff, out int constOff, out int sentinelOff)
    {
        // Layout:
        //   0x000..0x01F: mach_header_64 (32B)
        //   0x020..0x107: LC_SEGMENT_64 __TEXT (72B + 2 * 80B = 232B)
        //   0x108..0x19F: LC_SEGMENT_64 __DATA (72B + 1 * 80B = 152B)
        //   0x1A0..0x1BF: __TEXT,__text (32B)
        //   0x1C0..0x1DF: __TEXT,__const (32B)
        //   0x1E0..0x1EF: __DATA,__data (16B, holds OBPYOVL1 sentinel at 0x1E0)
        const int textCmdSize = 72 + 2 * 80;
        const int dataCmdSize = 72 + 80;
        textOff = 0x1A0;
        constOff = 0x1C0;
        sentinelOff = 0x1E0;
        var image = new byte[0x1F0];

        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0), 0xFEEDFACFu); // MH_MAGIC_64
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(4), 0x0100000Cu); // CPU_TYPE_ARM64
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(16), 2);          // ncmds
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(20), textCmdSize + dataCmdSize);

        // __TEXT segment command
        var c = 32;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u); // LC_SEGMENT_64
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), textCmdSize);
        "__TEXT"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 64), 2); // nsects

        // __text section
        var s = c + 72;
        "__text"u8.CopyTo(image.AsSpan(s));
        "__TEXT"u8.CopyTo(image.AsSpan(s + 16));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 40), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 48), (uint)textOff);

        // __const section
        s += 80;
        "__const"u8.CopyTo(image.AsSpan(s));
        "__TEXT"u8.CopyTo(image.AsSpan(s + 16));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 40), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 48), (uint)constOff);

        // __DATA segment command
        c += textCmdSize;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), dataCmdSize);
        "__DATA"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 64), 1);

        s = c + 72;
        "__data"u8.CopyTo(image.AsSpan(s));
        "__DATA"u8.CopyTo(image.AsSpan(s + 16));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 40), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 48), (uint)sentinelOff);

        for (var i = 0; i < 32; i++)
        {
            image[textOff + i] = (byte)(0x20 + i);
            image[constOff + i] = (byte)(0x70 + i);
        }
        NativePacker.Sentinel.CopyTo(image.AsSpan(sentinelOff));
        return image;
    }

    private static byte[] BuildSyntheticMachO64WithLinkEditAndSig(
        out uint origNcmds,
        out uint origSizeOfCmds,
        out int sentinelOff,
        out int linkEditFileOff,
        out int sigDataOff,
        out byte[] uuidBytes)
    {
        // Load commands: __TEXT (232B), __DATA (152B), __LINKEDIT (72B), LC_CODE_SIGNATURE (16B), LC_UUID (24B).
        const int textCmdSize = 72 + 2 * 80;
        const int dataCmdSize = 72 + 80;
        const int linkEditCmdSize = 72;
        const int codeSigCmdSize = 16;
        const int uuidCmdSize = 24;
        origNcmds = 5u;
        origSizeOfCmds = textCmdSize + dataCmdSize + linkEditCmdSize + codeSigCmdSize + uuidCmdSize;

        var textOff = 32 + (int)origSizeOfCmds;
        var constOff = textOff + 32;
        sentinelOff = constOff + 32;
        linkEditFileOff = sentinelOff + 16;
        const int linkEditPreSigSize = 32;
        sigDataOff = linkEditFileOff + linkEditPreSigSize;
        const int sigDataSize = 48;
        var totalSize = sigDataOff + sigDataSize;

        var image = new byte[totalSize];
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0), 0xFEEDFACFu);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(4), 0x0100000Cu);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(16), origNcmds);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(20), origSizeOfCmds);

        // __TEXT
        var c = 32;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), textCmdSize);
        "__TEXT"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 64), 2);
        var s = c + 72;
        "__text"u8.CopyTo(image.AsSpan(s));
        "__TEXT"u8.CopyTo(image.AsSpan(s + 16));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 40), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 48), (uint)textOff);
        s += 80;
        "__const"u8.CopyTo(image.AsSpan(s));
        "__TEXT"u8.CopyTo(image.AsSpan(s + 16));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 40), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 48), (uint)constOff);

        // __DATA
        c += textCmdSize;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), dataCmdSize);
        "__DATA"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 64), 1);
        s = c + 72;
        "__data"u8.CopyTo(image.AsSpan(s));
        "__DATA"u8.CopyTo(image.AsSpan(s + 16));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(s + 40), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(s + 48), (uint)sentinelOff);

        // __LINKEDIT
        c += dataCmdSize;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x19u);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), linkEditCmdSize);
        "__LINKEDIT"u8.CopyTo(image.AsSpan(c + 8));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(c + 32), 0x4000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(c + 40), (ulong)linkEditFileOff);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(c + 48), (ulong)(linkEditPreSigSize + sigDataSize));

        // LC_CODE_SIGNATURE (placed before LC_UUID so shifting is exercised)
        c += linkEditCmdSize;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x1Du);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), codeSigCmdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 8), (uint)sigDataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 12), sigDataSize);

        // LC_UUID
        c += codeSigCmdSize;
        uuidBytes = [0x10, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xF0, 0x01];
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c), 0x1Bu);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(c + 4), uuidCmdSize);
        uuidBytes.CopyTo(image.AsSpan(c + 8));

        for (var i = 0; i < 32; i++)
        {
            image[textOff + i] = (byte)(0x30 + i);
            image[constOff + i] = (byte)(0x80 + i);
        }
        NativePacker.Sentinel.CopyTo(image.AsSpan(sentinelOff));
        for (var i = 0; i < sigDataSize; i++)
            image[sigDataOff + i] = (byte)(0xAA + (i & 0x0F));

        return image;
    }

    private static bool TryLocateBootstrapRcDataResource(byte[] peBytes, out int offset, out int size)
    {
        offset = 0;
        size = 0;
        using var pe = new PEReader(new MemoryStream(peBytes, writable: false));
        var rsrc = pe.PEHeaders.SectionHeaders.FirstOrDefault(s => s.Name == ".rsrc");
        if (rsrc.SizeOfRawData == 0)
            return false;

        var baseOff = rsrc.PointerToRawData;
        var baseRva = rsrc.VirtualAddress;
        var endOff = baseOff + rsrc.SizeOfRawData;

        bool Find(int dirRel, int depth, string[] path, out int foundOff, out int foundSize)
        {
            foundOff = 0;
            foundSize = 0;
            var dirOff = baseOff + dirRel;
            if (dirOff < baseOff || dirOff + 16 > endOff)
                return false;

            var named = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(dirOff + 12));
            var ids = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(dirOff + 14));
            var total = named + ids;
            for (var i = 0; i < total; i++)
            {
                var entryOff = dirOff + 16 + i * 8;
                if (entryOff + 8 > endOff)
                    return false;

                var nameOrId = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(entryOff));
                var dataOrSub = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(entryOff + 4));

                string label;
                if ((nameOrId & 0x80000000u) != 0)
                {
                    var strOff = baseOff + (int)(nameOrId & 0x7FFFFFFFu);
                    if (strOff + 2 > endOff)
                        return false;
                    var charLen = BinaryPrimitives.ReadUInt16LittleEndian(peBytes.AsSpan(strOff));
                    if (strOff + 2 + charLen * 2 > endOff)
                        return false;
                    label = Encoding.Unicode.GetString(peBytes, strOff + 2, charLen * 2);
                }
                else
                {
                    label = nameOrId.ToString();
                }

                var nextPath = path.Append(label).ToArray();
                if ((dataOrSub & 0x80000000u) != 0)
                {
                    if (depth < 4 && Find((int)(dataOrSub & 0x7FFFFFFFu), depth + 1, nextPath, out foundOff, out foundSize))
                        return true;
                }
                else if (nextPath.Length >= 2 && nextPath[0] == "10" && nextPath[1] == "BOOTSTRAP")
                {
                    var entryDataOff = baseOff + (int)dataOrSub;
                    if (entryDataOff + 16 > endOff)
                        return false;
                    var rva = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(entryDataOff));
                    var sz = BinaryPrimitives.ReadUInt32LittleEndian(peBytes.AsSpan(entryDataOff + 4));
                    var fileOff = baseOff + (int)(rva - (uint)baseRva);
                    if (fileOff < 0 || fileOff + sz > peBytes.Length)
                        return false;
                    foundOff = fileOff;
                    foundSize = (int)sz;
                    return true;
                }
            }

            return false;
        }

        return Find(0, 0, [], out offset, out size);
    }

    private static System.Reflection.Assembly CompileBootstrap(AssemblyLoadContext alc)
    {
        var repoRoot = RepoRoot();
        var bsDir = Path.Combine(repoRoot, "Src", "Obfy.PackedBootstrap");
        var trees = new[]
        {
            CSharpSyntaxTree.ParseText("""
                global using System;
                global using System.Collections.Generic;
                global using System.IO;
                global using System.Linq;
                global using System.Threading;
                global using System.Threading.Tasks;
                """),
            CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(bsDir, "PackedBootstrap.cs"))),
            CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(bsDir, "MethodImageDecryptor.cs")))
        };

        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var comp = CSharpCompilation.Create(
            $"Obfy.PackedBootstrap.Test{Guid.NewGuid():N}",
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));

        using var pe = new MemoryStream();
        var emit = comp.Emit(pe);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        pe.Position = 0;
        return alc.LoadFromStream(pe);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find Obfy.sln.");
    }
}
