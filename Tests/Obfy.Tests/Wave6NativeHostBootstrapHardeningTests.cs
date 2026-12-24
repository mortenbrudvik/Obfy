using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave6NativeHostBootstrapHardeningTests : IDisposable
{
    private const string GlobalUsings =
        "global using System; global using System.IO; global using System.Threading; " +
        "global using System.Threading.Tasks; global using System.Collections.Generic; global using System.Linq;";

    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave6-nh");

    [UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Winapi)]
    private delegate int ObfyPackedRunDelegate(IntPtr payload, int length, IntPtr hostDigest, int hostDigestLen);

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void NativeHost_EmbeddedBinary_HasEncryptedBootstrap_ZeroPlaintextMetadataOrStrings_AndNonMzResource()
    {
        var exe = LoadEmbeddedNativeHost();

        string[] forbiddenStrings =
        [
            "Obfy.PackedBootstrap",
            "MethodImageDecryptor",
            "ObfyPackedRun",
            "Obfy.Runtime.PackedBootstrap",
            "Obfy.PackedHostDigest"
        ];

        foreach (var text in forbiddenStrings)
        {
            exe.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text))
                .ShouldBe(-1, $"UTF-8 '{text}' must not appear in Obfy.NativeHost.exe");
            exe.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text))
                .ShouldBe(-1, $"UTF-16LE '{text}' must not appear in Obfy.NativeHost.exe");
        }

        TryLocateBootstrapRcDataResource(exe, out var bootstrapOffset, out var bootstrapSize).ShouldBeTrue(
            "Obfy.NativeHost.exe must contain BOOTSTRAP RCDATA resource.");
        bootstrapSize.ShouldBeGreaterThan(28, "BOOTSTRAP RCDATA must contain 12B nonce + 16B tag + ciphertext.");

        var isMz = exe[bootstrapOffset] == (byte)'M' && exe[bootstrapOffset + 1] == (byte)'Z';
        isMz.ShouldBeFalse("BOOTSTRAP RCDATA resource must be encrypted and must not start with MZ.");

        using (var pe = new PEReader(new MemoryStream(exe, writable: false)))
        {
            var rsrc = pe.PEHeaders.SectionHeaders.Single(s => s.Name == ".rsrc");
            var rsrcSlice = exe.AsSpan(rsrc.PointerToRawData, rsrc.SizeOfRawData);
            rsrcSlice.IndexOf(Encoding.ASCII.GetBytes("This program cannot be run in DOS mode"))
                .ShouldBe(-1, ".rsrc must not contain plaintext DOS stub of Obfy.PackedBootstrap.dll.");
            rsrcSlice.IndexOf(Encoding.Unicode.GetBytes("This program cannot be run in DOS mode"))
                .ShouldBe(-1, ".rsrc must not contain UTF-16 DOS stub of Obfy.PackedBootstrap.dll.");
        }

        var nativeHostDir = Path.Combine(RepoRoot(), "Src", "Obfy.NativeHost");
        File.ReadAllText(Path.Combine(nativeHostDir, "host.c")).ShouldContain("#include \"host.generated.h\"");
        File.Exists(Path.Combine(nativeHostDir, "host.bootstrap.bin")).ShouldBeFalse();
        File.Exists(Path.Combine(nativeHostDir, "host.generated.h")).ShouldBeFalse();
        File.Exists(Path.Combine(nativeHostDir, "host.generated.rc")).ShouldBeFalse();
        File.Exists(Path.Combine(nativeHostDir, "host.res")).ShouldBeFalse();
        File.Exists(Path.Combine(nativeHostDir, "host.lib")).ShouldBeFalse();
    }

    [Fact]
    public void PackedBootstrap_ObfyPackedRun_RejectsNullAndWrongLengthHostDigest_AndScrubsBuffers()
    {
        var alc = new AssemblyLoadContext($"wave6-bs-reject-{Guid.NewGuid():N}", isCollectible: true);
        var previousDigest = AppContext.GetData("Obfy.PackedHostDigest");
        try
        {
            AppContext.SetData("Obfy.PackedHostDigest", null);
            var bootstrap = CompileBootstrapToAlc(alc);
            var bootstrapType = bootstrap.GetType("Obfy.Runtime.PackedBootstrap")!;
            var runMethod = bootstrapType.GetMethod("ObfyPackedRun", BindingFlags.Public | BindingFlags.Static)!;
            runMethod.ShouldNotBeNull();

            var parameters = runMethod.GetParameters();
            parameters.Length.ShouldBe(4);
            parameters[0].ParameterType.ShouldBe(typeof(IntPtr));
            parameters[1].ParameterType.ShouldBe(typeof(int));
            parameters[2].ParameterType.ShouldBe(typeof(IntPtr));
            parameters[3].ParameterType.ShouldBe(typeof(int));

            var attr = runMethod.GetCustomAttribute<UnmanagedCallersOnlyAttribute>();
            attr.ShouldNotBeNull();
            attr!.EntryPoint.ShouldBe("ObfyPackedRun");

            var run = Marshal.GetDelegateForFunctionPointer<ObfyPackedRunDelegate>(
                runMethod.MethodHandle.GetFunctionPointer());

            const int payloadLen = 64;
            const byte canary = 0xA5;
            var payloadPtr = Marshal.AllocHGlobal(payloadLen + 1);
            var digestPtr = Marshal.AllocHGlobal(65);
            try
            {
                void ResetBuffers()
                {
                    var pBuf = new byte[payloadLen + 1];
                    Array.Fill(pBuf, (byte)0x5C);
                    pBuf[payloadLen] = canary;
                    Marshal.Copy(pBuf, 0, payloadPtr, pBuf.Length);

                    var dBuf = new byte[65];
                    Array.Fill(dBuf, (byte)0x3E);
                    dBuf[64] = canary;
                    Marshal.Copy(dBuf, 0, digestPtr, dBuf.Length);
                }

                // 1. Null hostDigest pointer must fail fast and scrub payload.
                ResetBuffers();
                run(payloadPtr, payloadLen, IntPtr.Zero, 32).ShouldBe(1);
                ReadManaged(payloadPtr, payloadLen + 1).AsSpan(0, payloadLen).ToArray().ShouldAllBe(b => b == 0);
                Marshal.ReadByte(payloadPtr, payloadLen).ShouldBe(canary);

                // 2. Wrong hostDigest lengths must fail fast and scrub payload without reading/writing past digest.
                foreach (var badLen in new[] { -1, 0, 1, 16, 31, 33, 64 })
                {
                    ResetBuffers();
                    run(payloadPtr, payloadLen, digestPtr, badLen).ShouldBe(1);
                    ReadManaged(payloadPtr, payloadLen + 1).AsSpan(0, payloadLen).ToArray().ShouldAllBe(b => b == 0);
                    Marshal.ReadByte(payloadPtr, payloadLen).ShouldBe(canary);
                    Marshal.ReadByte(digestPtr, 64).ShouldBe(canary);
                }

                // 3. Invalid payload pointer/length with valid hostDigest must fail fast and scrub hostDigest.
                ResetBuffers();
                run(IntPtr.Zero, payloadLen, digestPtr, 32).ShouldBe(1);
                ReadManaged(digestPtr, 33).AsSpan(0, 32).ToArray().ShouldAllBe(b => b == 0);
                Marshal.ReadByte(digestPtr, 64).ShouldBe(canary);
                ResetBuffers();
                run(payloadPtr, 0, digestPtr, 32).ShouldBe(1);
                ReadManaged(digestPtr, 33).AsSpan(0, 32).ToArray().ShouldAllBe(b => b == 0);
                Marshal.ReadByte(digestPtr, 64).ShouldBe(canary);

                AppContext.GetData("Obfy.PackedHostDigest").ShouldBeNull();
            }
            finally
            {
                Marshal.FreeHGlobal(payloadPtr);
                Marshal.FreeHGlobal(digestPtr);
            }
        }
        finally
        {
            AppContext.SetData("Obfy.PackedHostDigest", previousDigest);
            alc.Unload();
        }
    }

    [Fact]
    public void PackedBootstrap_ObfyPackedRun_ValidHostDigest_PublishesLowercaseHexDigestBeforeEntryPoint()
    {
        var bootstrapDir = Path.Combine(RepoRoot(), "Src", "Obfy.PackedBootstrap");
        var bootstrapSource = File.ReadAllText(Path.Combine(bootstrapDir, "PackedBootstrap.cs"));
        var decryptorSource = File.ReadAllText(Path.Combine(bootstrapDir, "MethodImageDecryptor.cs"));

        var bootstrapDll = CompileAssemblyToDisk(
            _dir,
            "BootstrapUnderTest",
            OutputKind.DynamicallyLinkedLibrary,
            Array.Empty<string>(),
            GlobalUsings,
            bootstrapSource,
            decryptorSource);

        var payloadExe = CompileAssemblyToDisk(
            _dir,
            "ProbePayload",
            OutputKind.ConsoleApplication,
            Array.Empty<string>(),
            """
            using System;
            using System.Runtime.CompilerServices;

            public static class Program
            {
                private static string? _initDigest;

                [ModuleInitializer]
                internal static void Init()
                {
                    _initDigest = AppContext.GetData("Obfy.PackedHostDigest") as string;
                }

                public static int Main()
                {
                    Console.WriteLine("INIT_DIGEST=" + (_initDigest ?? "<null>"));
                    Console.WriteLine("MAIN_DIGEST=" + (AppContext.GetData("Obfy.PackedHostDigest") as string ?? "<null>"));
                    return 27;
                }
            }
            """);

        var invokerExe = CompileAssemblyToDisk(
            _dir,
            "BootstrapInvoker",
            OutputKind.ConsoleApplication,
            new[] { bootstrapDll },
            """
            using System;
            using System.IO;
            using System.Reflection;
            using System.Runtime.InteropServices;

            public static class Invoker
            {
                [UnmanagedFunctionPointer(CallingConvention.Winapi)]
                private delegate int ObfyPackedRunDelegate(IntPtr payload, int length, IntPtr hostDigest, int hostDigestLen);

                public static int Main(string[] args)
                {
                    var payloadBytes = File.ReadAllBytes(args[0]);
                    var digestBytes = Convert.FromHexString(args[1]);
                    var payloadPtr = Marshal.AllocHGlobal(payloadBytes.Length);
                    var digestPtr = Marshal.AllocHGlobal(digestBytes.Length);
                    try
                    {
                        Marshal.Copy(payloadBytes, 0, payloadPtr, payloadBytes.Length);
                        Marshal.Copy(digestBytes, 0, digestPtr, digestBytes.Length);

                        var runMethod = typeof(Obfy.Runtime.PackedBootstrap)
                            .GetMethod("ObfyPackedRun", BindingFlags.Public | BindingFlags.Static)!;
                        var run = Marshal.GetDelegateForFunctionPointer<ObfyPackedRunDelegate>(
                            runMethod.MethodHandle.GetFunctionPointer());

                        var rc = run(payloadPtr, payloadBytes.Length, digestPtr, digestBytes.Length);

                        var payloadZeroed = true;
                        for (var i = 0; i < payloadBytes.Length; i++)
                        {
                            if (Marshal.ReadByte(payloadPtr, i) != 0)
                            {
                                payloadZeroed = false;
                                break;
                            }
                        }

                        var digestZeroed = true;
                        for (var i = 0; i < digestBytes.Length; i++)
                        {
                            if (Marshal.ReadByte(digestPtr, i) != 0)
                            {
                                digestZeroed = false;
                                break;
                            }
                        }

                        Console.WriteLine("PAYLOAD_ZEROED=" + payloadZeroed);
                        Console.WriteLine("DIGEST_ZEROED=" + digestZeroed);
                        return rc;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(payloadPtr);
                        Marshal.FreeHGlobal(digestPtr);
                    }
                }
            }
            """);
        WriteRuntimeConfig(invokerExe);

        var rawDigest = SHA256.HashData("obfy-wave6-test-digest"u8);
        var expectedHex = Convert.ToHexString(rawDigest).ToLowerInvariant();

        var (exit, stdout, stderr) = RunDotnet(invokerExe, $"\"{payloadExe}\" {expectedHex}");
        exit.ShouldBe(27, $"stdout={stdout}\nstderr={stderr}");
        stdout.ShouldContain($"INIT_DIGEST={expectedHex}");
        stdout.ShouldContain($"MAIN_DIGEST={expectedHex}");
        stdout.ShouldContain("PAYLOAD_ZEROED=True");
        stdout.ShouldContain("DIGEST_ZEROED=True");
    }

    [Fact]
    public void NativePacked_ForwardsAuthenticatedHostBindingDigest_ToAppContext()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            public static class Program
            {
                public static int Main()
                {
                    var digest = AppContext.GetData("Obfy.PackedHostDigest") as string;
                    Console.WriteLine("DIGEST=" + (digest ?? "<null>"));
                    return digest is { Length: 64 } ? 0 : 1;
                }
            }
            """;

        var input = CoreServicesTestSupport.CompileExe(_dir, "DigestForwardApp", source);
        var packed = Path.Combine(_dir, "DigestForwardApp.packed.exe");
        File.Copy(input, packed);
        NativePacker.Pack(packed, new ObfySettings { Packing = { Enabled = true } }, input);

        var expectedHex = Convert.ToHexString(
            NativePacker.ComputeHostBindingHash(File.ReadAllBytes(packed))).ToLowerInvariant();

        var (exit, stdout, stderr) = RunNative(packed);
        exit.ShouldBe(0, stderr);
        stdout.ShouldContain($"DIGEST={expectedHex}");
    }

    [Fact]
    public void NativePacked_TamperedBootstrapRsrc_EvenWhenReboundToOverlay_FailsBootstrapDecryption()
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

        var input = CoreServicesTestSupport.CompileExe(_dir, "ReboundBootstrapApp", source);
        var managed = File.ReadAllBytes(input);
        var stub = LoadEmbeddedNativeHost();

        TryLocateBootstrapRcDataResource(stub, out var bsOff, out var bsSize).ShouldBeTrue();
        bsSize.ShouldBeGreaterThan(28);
        stub[bsOff + 28] ^= 0x01; // Tamper bootstrap ciphertext inside .rsrc before computing overlay binding hash.

        var sentinelAt = stub.AsSpan().IndexOf(NativePacker.Sentinel);
        sentinelAt.ShouldBeGreaterThanOrEqualTo(0);
        BinaryPrimitives.WriteUInt64LittleEndian(stub.AsSpan(sentinelAt), (ulong)stub.Length);

        using (var pe = new PEReader(new MemoryStream(stub, writable: false)))
        {
            var subsystemOffset = pe.PEHeaders.PEHeaderStartOffset + 68;
            BinaryPrimitives.WriteUInt16LittleEndian(stub.AsSpan(subsystemOffset), (ushort)Subsystem.WindowsCui);
        }

        var runtimeConfigJson = NativePacker.BuildRuntimeConfig(8, input);
        var runtimeConfigBytes = Encoding.UTF8.GetBytes(runtimeConfigJson);
        var runtimeConfigSha256 = SHA256.HashData(runtimeConfigBytes);
        var bindingHash = NativePacker.ComputeHostBindingHash(stub);

        var key = RandomNumberGenerator.GetBytes(NativePacker.OverlayHeader.KeySize);
        var nonce = RandomNumberGenerator.GetBytes(NativePacker.OverlayHeader.NonceSize);
        var shareA = RandomNumberGenerator.GetBytes(NativePacker.OverlayHeader.KeySize);
        var shareB = new byte[NativePacker.OverlayHeader.KeySize];
        for (var i = 0; i < NativePacker.OverlayHeader.KeySize; i++)
            shareB[i] = (byte)(key[i] ^ shareA[i] ^ nonce[i % NativePacker.OverlayHeader.NonceSize] ^ bindingHash[i]);

        var ciphertext = new byte[managed.Length];
        var header = NativePacker.BuildHeader(
            (uint)ciphertext.Length,
            nonce,
            shareA,
            shareB,
            8,
            runtimeConfigSha256,
            NativePacker.OverlayHeader.FlagRequired);
        using (var aes = new AesGcm(key, NativePacker.OverlayHeader.TagSize))
        {
            aes.Encrypt(
                nonce,
                managed,
                ciphertext,
                header.AsSpan(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize),
                header.AsSpan(0, NativePacker.OverlayHeader.AadSize));
        }

        var packed = Path.Combine(_dir, "ReboundBootstrapApp.packed.exe");
        using (var fs = File.Create(packed))
        {
            fs.Write(stub);
            fs.Write(header);
            fs.Write(ciphertext);
        }
        File.WriteAllBytes(NativePacker.RuntimeConfigPathFor(packed), runtimeConfigBytes);

        var (exit, stdout, stderr) = RunNative(packed);
        exit.ShouldBe(1);
        stdout.ShouldNotContain("PAYLOAD_RAN");
        stderr.ShouldContain("bootstrap missing");
    }

    [Fact]
    public async Task NativePacked_AntiTamper_RequiresForwardedHostDigest_WhenEntryAssemblyIsNull()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string pluginSource = """
            public static class ProtectedPlugin
            {
                public static int GetValue() => 42;
            }
            """;

        var pluginIn = CoreServicesTestSupport.CompileLibrary(_dir, "ProtectedPlugin", pluginSource);
        var packedPluginOut = Path.Combine(_dir, "ProtectedPlugin.packed-ready.dll");
        var unpackedPluginOut = Path.Combine(_dir, "ProtectedPlugin.unpacked.dll");

        using var container = CoreServicesTestSupport.BuildContainer();

        // 1. Native-packed library profile (Packing = { Enabled = true, Rid = "win-x64" }) injects
        // VerifyPackedHostDigest and enforces forwarded host digest when GetEntryAssembly() == null.
        var packedPluginSettings = CoreServicesTestSupport.AllOff();
        packedPluginSettings.Protection.AntiTamper.Enabled = true;
        packedPluginSettings.Protection.AntiTamper.CheckModuleInitializer = true;
        packedPluginSettings.Protection.AntiTamper.CheckEntryPoint = false;
        packedPluginSettings.Packing.Enabled = true;
        packedPluginSettings.Packing.Rid = "win-x64";

        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var packedCtx = await processor.LoadAsync(pluginIn, packedPluginSettings);
        var pipeRes = await pipeline.ExecuteAsync(packedCtx);
        pipeRes.Success.ShouldBeTrue(pipeRes.ErrorMessage);
        await processor.SaveAsync(packedCtx, packedPluginOut);

        using (var packedMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(packedPluginOut)))
        {
            var at = packedMod.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
            at.FindMethod("VerifyPackedHostDigest").ShouldNotBeNull();
        }

        // 2. Unpacked library (Packing.Enabled = false) omits VerifyPackedHostDigest so non-Obfy
        // native hosts (where GetEntryAssembly() == null) do not unexpectedly FailFast.
        var unpackedPluginSettings = CoreServicesTestSupport.AllOff();
        unpackedPluginSettings.Protection.AntiTamper.Enabled = true;
        unpackedPluginSettings.Protection.AntiTamper.CheckModuleInitializer = true;
        unpackedPluginSettings.Protection.AntiTamper.CheckEntryPoint = false;
        unpackedPluginSettings.Packing.Enabled = false;

        var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(pluginIn, unpackedPluginOut, unpackedPluginSettings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        using (var unpackedMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(unpackedPluginOut)))
        {
            var at = unpackedMod.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
            at.FindMethod("VerifyPackedHostDigest").ShouldBeNull();
        }

        const string hostSource = """
            using System;
            using System.IO;
            using System.Runtime.Loader;

            public static class Program
            {
                public static int Main(string[] args)
                {
                    if (args.Length > 1 && args[1] == "clear")
                        AppContext.SetData("Obfy.PackedHostDigest", null);
                    else if (args.Length > 1 && args[1] == "corrupt")
                        AppContext.SetData("Obfy.PackedHostDigest", new string('z', 64));
                    else if (args.Length > 1 && args[1] == "zeros")
                        AppContext.SetData("Obfy.PackedHostDigest", new string('0', 64));

                    var bytes = File.ReadAllBytes(args[0]);
                    var asm = AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(bytes));
                    return (int)asm.GetType("ProtectedPlugin")!.GetMethod("GetValue")!.Invoke(null, null)!;
                }
            }
            """;

        var hostIn = CoreServicesTestSupport.CompileExe(_dir, "PluginHost", hostSource);
        var hostPacked = Path.Combine(_dir, "PluginHost.packed.exe");
        File.Copy(hostIn, hostPacked);
        NativePacker.Pack(hostPacked, new ObfySettings { Packing = { Enabled = true } }, hostIn);

        var (okExit, _, okErr) = RunNative(hostPacked, $"\"{packedPluginOut}\" keep");
        okExit.ShouldBe(42, okErr);

        foreach (var mode in new[] { "clear", "corrupt", "zeros" })
        {
            var (failExit, _, failErr) = RunNative(hostPacked, $"\"{packedPluginOut}\" {mode}");
            failExit.ShouldNotBe(0);
            failExit.ShouldNotBe(42);
            failErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
        }

        foreach (var mode in new[] { "clear", "zeros" })
        {
            var (unpackedExit, _, unpackedErr) = RunNative(hostPacked, $"\"{unpackedPluginOut}\" {mode}");
            unpackedExit.ShouldBe(42, unpackedErr);
        }
    }

    [Fact]
    public async Task NativePacked_AntiTamperVerifyInMemoryIl_WithIntegrityBoundStringEncryptionAndMethodEncryption_RunsAndDetectsIlTamper()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string source = """
            using System;

            public static class SecretLogic
            {
                public static int Compute(int a, int b) => (a * 13) + (b ^ 0x17) + 4;
                public static string Label() => "OBFY-WAVE6-PACKED-INTEGRITY-SECRET-8821";
            }

            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("VALUE=" + SecretLogic.Compute(5, 20));
                    Console.WriteLine("LABEL=" + SecretLogic.Label());
                    return 0;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, "Wave6ComboApp", source);
        var packedOut = Path.Combine(_dir, "Wave6ComboApp.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Aes256;
        settings.Protection.MethodEncryption = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.PreservePublicApi = true;
        settings.Packing.Enabled = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputPath, packedOut, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
        result.Statistics.MethodsEncrypted.ShouldBeGreaterThan(0);

        var expectedVal = (5 * 13) + (20 ^ 0x17) + 4;
        var (okExit, okOut, okErr) = RunNative(packedOut);
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain($"VALUE={expectedVal}");
        okOut.ShouldContain("LABEL=OBFY-WAVE6-PACKED-INTEGRITY-SECRET-8821");

        // Now build pre-pack protected PE (without SymbolRenaming so we can locate <AntiDebug>.Check deterministically),
        // confirm VerifyInMemoryIl monitors <AntiDebug>.Check, tamper 1 byte of its IL operand (500 -> 501),
        // pack with NativePacker, and confirm VerifyInMemoryIl catches the IL tamper at runtime!
        var tamperPrepDir = Path.Combine(_dir, "tamper-prep");
        Directory.CreateDirectory(tamperPrepDir);
        var prePackInput = CoreServicesTestSupport.CompileExe(tamperPrepDir, "Wave6IlTamperApp", source);
        var prePackManaged = Path.Combine(tamperPrepDir, "Wave6IlTamperApp.prepack.exe");
        var tamperedPacked = Path.Combine(tamperPrepDir, "Wave6IlTamperApp.tampered-packed.exe");

        var prePackSettings = CoreServicesTestSupport.AllOff();
        prePackSettings.Protection.AntiDebug = true;
        prePackSettings.Protection.AntiTamper.Enabled = true;
        prePackSettings.Protection.AntiTamper.VerifyInMemoryIl = true;
        prePackSettings.Protection.AntiTamper.CheckEntryPoint = true;
        prePackSettings.Protection.AntiTamper.CheckModuleInitializer = true;
        prePackSettings.StringEncryption.Enabled = true;
        prePackSettings.StringEncryption.Algorithm = EncryptionAlgorithm.Aes256;
        prePackSettings.Protection.MethodEncryption = true;
        prePackSettings.Packing.Enabled = true;

        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(prePackInput, prePackSettings);
        var pipeRes = await pipeline.ExecuteAsync(context);
        pipeRes.Success.ShouldBeTrue(pipeRes.ErrorMessage);

        context.AntiTamperMetadata.ShouldNotBeNull();
        context.AntiTamperMetadata!.InMemoryIlMethods
            .ShouldContain(m => m.DeclaringType.Name == "<AntiDebug>" && m.Name == "Check");

        await processor.SaveAsync(context, prePackManaged);

        var peBytes = await File.ReadAllBytesAsync(prePackManaged);
        using (var mod = ModuleDefMD.Load(peBytes))
        {
            var check = mod.Types.Single(t => t.Name == "<AntiDebug>").FindMethod("Check")!;
            var rvaOffset = (int)mod.Metadata.PEImage.ToFileOffset(check.RVA);
            var flags = peBytes[rvaOffset];
            var headerBytes = (flags & 0x03) == 0x03 ? ((peBytes[rvaOffset + 1] >> 4) * 4) : 1;
            var ilStart = rvaOffset + headerBytes;
            var throttleInstr = check.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldc_I4 && i.GetLdcI4Value() == 500);
            var operandOffset = ilStart + (int)throttleInstr.Offset + 1;
            BinaryPrimitives.ReadInt32LittleEndian(peBytes.AsSpan(operandOffset)).ShouldBe(500);
            peBytes[operandOffset] ^= 0x01; // 500 -> 501
        }

        await File.WriteAllBytesAsync(tamperedPacked, peBytes);
        NativePacker.Pack(
            tamperedPacked,
            prePackSettings,
            prePackInput,
            context.MethodEncryptionMetadata,
            selfContainedOutputDirectory: null,
            deferRuntimeStaging: false,
            out _,
            context.MethodEncryptionParams,
            context.AntiTamperHostDigestMarker);

        var (tamperExit, tamperOut, tamperErr) = RunNative(tamperedPacked);
        tamperExit.ShouldNotBe(0);
        tamperOut.ShouldNotContain("LABEL=OBFY-WAVE6-PACKED-INTEGRITY-SECRET-8821");
        tamperErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
    }

    [Fact]
    public async Task PackedBootstrap_ObfyPackedRun_UnwrapsOm3Envelope_AndPinnedHostDigestRejectsMismatch()
    {
        const string source = """
            using System;
            public static class SecretCalc
            {
                public static int Compute(int x) => x * 6 + 6;
            }
            public static class Program
            {
                public static int Main() => SecretCalc.Compute(6);
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileExe(_dir, "Om3App", source);
        var outputPath = Path.Combine(_dir, "Om3App.prepack.exe");
        var packedOut = Path.Combine(_dir, "Om3App.packed.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.MethodEncryption = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var pipeRes = await pipeline.ExecuteAsync(context);
        pipeRes.Success.ShouldBeTrue(pipeRes.ErrorMessage);
        await processor.SaveAsync(context, outputPath);

        context.MethodEncryptionParams.ShouldNotBeNull();
        context.AntiTamperHostDigestMarker.ShouldNotBeNull();

        File.Copy(outputPath, packedOut, overwrite: true);
        NativePacker.Pack(
            packedOut,
            settings,
            inputPath,
            context.MethodEncryptionMetadata,
            selfContainedOutputDirectory: null,
            deferRuntimeStaging: false,
            out _,
            context.MethodEncryptionParams,
            context.AntiTamperHostDigestMarker);

        var packedBytes = await File.ReadAllBytesAsync(packedOut);
        var overlayOffset = -1;
        for (var i = 0; i <= packedBytes.Length - NativePacker.OverlayHeader.Size; i++)
        {
            if (packedBytes.AsSpan(i, NativePacker.Magic.Length).SequenceEqual(NativePacker.Magic) &&
                NativePacker.IsValidHeader(packedBytes.AsSpan(i, NativePacker.OverlayHeader.Size), i, packedBytes.Length))
            {
                overlayOffset = i;
                break;
            }
        }
        overlayOffset.ShouldBeGreaterThan(0);
        var header = packedBytes.AsSpan(overlayOffset, NativePacker.OverlayHeader.Size);
        var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.PayloadLengthOffset..]);
        var bindingHash = NativePacker.ComputeHostBindingHash(packedBytes.AsSpan(0, overlayOffset));
        var overlayKey = NativePacker.ReconstructKey(header, bindingHash);
        var plainEnvelope = new byte[payloadLen];
        using (var aes = new AesGcm(overlayKey, NativePacker.OverlayHeader.TagSize))
        {
            aes.Decrypt(
                header.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize),
                packedBytes.AsSpan(overlayOffset + NativePacker.OverlayHeader.Size, payloadLen),
                header.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize),
                plainEnvelope,
                header[..NativePacker.OverlayHeader.AadSize]);
        }

        plainEnvelope[0].ShouldBe((byte)0x4F);
        plainEnvelope[1].ShouldBe((byte)0x4D);
        plainEnvelope[2].ShouldBe((byte)0x33);
        plainEnvelope[3].ShouldBe((byte)0x01);

        var alc = new AssemblyLoadContext($"wave2a-om3-{Guid.NewGuid():N}", isCollectible: true);
        var prevDigest = AppContext.GetData("Obfy.PackedHostDigest");
        try
        {
            var bootstrap = CompileBootstrapToAlc(alc);
            var runMethod = bootstrap.GetType("Obfy.Runtime.PackedBootstrap")!
                .GetMethod("ObfyPackedRun", BindingFlags.Public | BindingFlags.Static)!;
            var run = Marshal.GetDelegateForFunctionPointer<ObfyPackedRunDelegate>(
                runMethod.MethodHandle.GetFunctionPointer());

            var payloadPtr = Marshal.AllocHGlobal(plainEnvelope.Length);
            var digestPtr = Marshal.AllocHGlobal(bindingHash.Length);
            try
            {
                // First verify exact bindingHash succeeds (6*6+6 = 42).
                Marshal.Copy(plainEnvelope, 0, payloadPtr, plainEnvelope.Length);
                Marshal.Copy(bindingHash, 0, digestPtr, bindingHash.Length);
                run(payloadPtr, plainEnvelope.Length, digestPtr, bindingHash.Length).ShouldBe(42);

                // Also verify a mismatched 64-hex digest is rejected by VerifyPackedHostDigest in the stamped PE.
                var peOnly = plainEnvelope.AsSpan(60).ToArray();
                Obfy.Runtime.MethodImageDecryptor.Decrypt(
                    peOnly,
                    context.MethodEncryptionParams!.GetMagicCopy(),
                    context.MethodEncryptionParams.TableNonceLo,
                    context.MethodEncryptionParams.TableNonceHi,
                    context.MethodEncryptionParams.GetKeyMaskCopy());
                var checkAlc = new AssemblyLoadContext($"wave2a-pin-{Guid.NewGuid():N}", isCollectible: true);
                try
                {
                    var loaded = checkAlc.LoadFromStream(new MemoryStream(peOnly, writable: false));
                    var atType = loaded.GetType("Obfy.Runtime.<AntiTamper>")!;
                    var verifyHost = atType.GetMethod("VerifyPackedHostDigest", BindingFlags.NonPublic | BindingFlags.Static)!;

                    AppContext.SetData("Obfy.PackedHostDigest", Convert.ToHexString(bindingHash).ToLowerInvariant());
                    ((bool)verifyHost.Invoke(null, null)!).ShouldBeTrue();

                    var wrongHash = (byte[])bindingHash.Clone();
                    wrongHash[0] ^= 0xFF;
                    AppContext.SetData("Obfy.PackedHostDigest", Convert.ToHexString(wrongHash).ToLowerInvariant());
                    ((bool)verifyHost.Invoke(null, null)!).ShouldBeFalse();
                }
                finally
                {
                    checkAlc.Unload();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(payloadPtr);
                Marshal.FreeHGlobal(digestPtr);
            }
        }
        finally
        {
            AppContext.SetData("Obfy.PackedHostDigest", prevDigest);
            alc.Unload();
        }
    }

    #region Helpers

    private static byte[] LoadEmbeddedNativeHost()
    {
        using var stream = typeof(NativePacker).Assembly.GetManifestResourceStream(NativePacker.EmbeddedName);
        stream.ShouldNotBeNull();
        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        return ms.ToArray();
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

    private static int RvaToFileOffset(ImmutableArray<SectionHeader> sections, int rva)
    {
        foreach (var s in sections)
        {
            if (rva >= s.VirtualAddress && rva - s.VirtualAddress < s.SizeOfRawData)
                return s.PointerToRawData + (rva - s.VirtualAddress);
        }

        return -1;
    }

    private static Assembly CompileBootstrapToAlc(AssemblyLoadContext alc)
    {
        var bootstrapDir = Path.Combine(RepoRoot(), "Src", "Obfy.PackedBootstrap");
        var bootstrapSource = File.ReadAllText(Path.Combine(bootstrapDir, "PackedBootstrap.cs"));
        var decryptorSource = File.ReadAllText(Path.Combine(bootstrapDir, "MethodImageDecryptor.cs"));
        var compilation = CSharpCompilation.Create(
            $"BootstrapUnderTest{Guid.NewGuid():N}",
            new[] { CSharpSyntaxTree.ParseText(GlobalUsings), CSharpSyntaxTree.ParseText(bootstrapSource), CSharpSyntaxTree.ParseText(decryptorSource) },
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        stream.Position = 0;
        return alc.LoadFromStream(stream);
    }

    private static string CompileAssemblyToDisk(
        string dir,
        string name,
        OutputKind kind,
        string[] extraReferences,
        params string[] sources)
    {
        Directory.CreateDirectory(dir);
        var refs = References().Concat(extraReferences.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)));
        var compilation = CSharpCompilation.Create(
            name,
            sources.Select(s => CSharpSyntaxTree.ParseText(s)),
            refs,
            new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));
        var ext = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
        var path = Path.Combine(dir, name + ext);
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static MetadataReference[] References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();

    private static byte[] ReadManaged(IntPtr ptr, int length)
    {
        var buf = new byte[length];
        Marshal.Copy(ptr, buf, 0, length);
        return buf;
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

    private static (int ExitCode, string StdOut, string StdErr) RunDotnet(string exePath, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{exePath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        return RunProcess(psi, "Child dotnet process timed out.");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunNative(string exePath, string args = "")
    {
        var psi = new ProcessStartInfo(exePath, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        return RunProcess(psi, "Packed native host timed out.");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(ProcessStartInfo psi, string timeoutMessage)
    {
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue(timeoutMessage);
        return (proc.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root (Obfy.sln) not found.");
    }

    #endregion
}
