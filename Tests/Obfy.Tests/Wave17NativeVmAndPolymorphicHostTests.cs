using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public sealed class Wave17NativeVmAndPolymorphicHostTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave17-nativevm");

    public void Dispose() => CoreServicesTestSupport.DeleteQuietly(_dir);

    private static string CurrentNativeHostRid()
    {
        if (OperatingSystem.IsWindows())
            return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        if (OperatingSystem.IsLinux())
            return "linux-x64";
        if (OperatingSystem.IsMacOS())
            return "osx-arm64";
        return "win-x64";
    }

    private static bool HostBinaryHasNativeVmSupport(string rid)
    {
        // Local dev boxes without MSVC may still have a pre-Phase-5 checked-in stub until refreshed from CI;
        // CI always rebuilds Obfy.NativeHost for every RID before running tests.
        var hostPath = Path.Combine(RepoRoot(), "Src", "Obfy.NativeHost", "dist", rid switch
        {
            "win-x64" => "Obfy.NativeHost.exe",
            "win-arm64" => "Obfy.NativeHost.win-arm64.exe",
            "linux-x64" => "Obfy.NativeHost.linux-x64",
            "osx-arm64" => "Obfy.NativeHost.osx-arm64",
            _ => "Obfy.NativeHost.exe"
        });
        if (!File.Exists(hostPath))
            return false;
        var bytes = File.ReadAllBytes(hostPath);
        // Check masked ONV1 XOR constant 0x5DCC601C (LE: 1C 60 CC 5D) emitted by vm_core.c.
        ReadOnlySpan<byte> marker = [0x1C, 0x60, 0xCC, 0x5D];
        return bytes.AsSpan().IndexOf(marker) >= 0;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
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

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments = "")
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Timed out running {fileName}");
        }
        proc.WaitForExit();
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    [Fact]
    public void SettingsAndConfig_NativeVmAndPolymorphicKeySchedule_CloneRoundTripAndGateCleanly()
    {
        var settings = new ObfySettings();
        settings.Virtualization.NativeVm.ShouldBeFalse();
        settings.Packing.PolymorphicKeySchedule.ShouldBeFalse();

        settings.Level = ObfuscationLevel.Custom;
        settings.Virtualization.Enabled = true;
        settings.Virtualization.NativeVm = true;
        settings.Packing.Enabled = true;
        settings.Packing.PolymorphicKeySchedule = true;

        var clone = settings.Clone();
        clone.Virtualization.NativeVm.ShouldBeTrue();
        clone.Packing.PolymorphicKeySchedule.ShouldBeTrue();
        clone.Virtualization.NativeVm = false;
        clone.Packing.PolymorphicKeySchedule = false;
        settings.Virtualization.NativeVm.ShouldBeTrue();
        settings.Packing.PolymorphicKeySchedule.ShouldBeTrue();

        const string json = """
            {
              "level": "standard",
              "virtualization": {
                "enabled": true,
                "nativeVm": true
              },
              "packing": {
                "enabled": true,
                "rid": "win-x64",
                "polymorphicKeySchedule": true
              }
            }
            """;
        var loaded = ObfyConfigLoader.LoadFromJson(json);
        loaded.UnknownKeys.ShouldBeEmpty();
        loaded.Settings.Virtualization.NativeVm.ShouldBeTrue();
        loaded.Settings.Packing.PolymorphicKeySchedule.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(loaded.Settings).ShouldBeTrue();

        // Gating disables NativeVm & PolymorphicKeySchedule when packing is disabled or portable.
        var unpacked = settings.Clone();
        unpacked.Packing.Enabled = false;
        var w1 = new List<string>();
        RuntimeProfileGating.Apply(unpacked, w1);
        unpacked.Virtualization.NativeVm.ShouldBeFalse();
        unpacked.Packing.PolymorphicKeySchedule.ShouldBeFalse();
        w1.ShouldContain(w => w.Contains("virtualization.nativeVm", StringComparison.Ordinal));
        w1.ShouldContain(w => w.Contains("packing.polymorphicKeySchedule", StringComparison.Ordinal));

        var portable = settings.Clone();
        portable.Packing.Rid = "portable";
        var w2 = new List<string>();
        RuntimeProfileGating.Apply(portable, w2);
        portable.Virtualization.NativeVm.ShouldBeFalse();
        portable.Packing.PolymorphicKeySchedule.ShouldBeFalse();

        // Gating disables NativeVm on NativeAOT / UnityIl2Cpp / BlazorWasm.
        foreach (var profile in new[] { RuntimeProfile.NativeAot, RuntimeProfile.UnityIl2Cpp, RuntimeProfile.BlazorWasm })
        {
            var gated = settings.Clone();
            gated.RuntimeProfile = profile;
            var wp = new List<string>();
            RuntimeProfileGating.Apply(gated, wp);
            gated.Virtualization.NativeVm.ShouldBeFalse();
            gated.Packing.PolymorphicKeySchedule.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task PolymorphicKeySchedule_TwoBuildsProduceDistinctPrograms_AndTamperingFailsAuth()
    {
        const string source = """
            using System;
            public static class Program
            {
                public static int Main()
                {
                    Console.WriteLine("POLY_OK=42");
                    return 0;
                }
            }
            """;

        var inDir = Path.Combine(_dir, "poly-in");
        var outDir1 = Path.Combine(_dir, "poly-out1");
        var outDir2 = Path.Combine(_dir, "poly-out2");
        Directory.CreateDirectory(inDir);
        Directory.CreateDirectory(outDir1);
        Directory.CreateDirectory(outDir2);

        var input = CoreServicesTestSupport.CompileExe(inDir, "PolyApp", source);
        var out1 = Path.Combine(outDir1, "PolyApp.exe");
        var out2 = Path.Combine(outDir2, "PolyApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Packing.Enabled = true;
        settings.Packing.Rid = "win-x64";
        settings.Packing.PolymorphicKeySchedule = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var r1 = await service.ObfuscateAsync(input, out1, settings);
        r1.Success.ShouldBeTrue(r1.ErrorMessage);
        var r2 = await service.ObfuscateAsync(input, out2, settings);
        r2.Success.ShouldBeTrue(r2.ErrorMessage);

        var b1 = await File.ReadAllBytesAsync(out1);
        var b2 = await File.ReadAllBytesAsync(out2);

        var off1 = FindOverlayOffset(b1);
        var off2 = FindOverlayOffset(b2);
        off1.ShouldBeGreaterThan(0);
        off2.ShouldBeGreaterThan(0);

        var flags1 = BinaryPrimitives.ReadUInt32LittleEndian(b1.AsSpan(off1 + NativePacker.OverlayHeader.FlagsOffset));
        (flags1 & NativePacker.OverlayHeader.FlagPolyKdf).ShouldBe(NativePacker.OverlayHeader.FlagPolyKdf);

        var prog1 = b1.AsSpan(off1 + NativePacker.OverlayHeader.Size, NativePacker.OverlayHeader.PolyKdfSize).ToArray();
        var prog2 = b2.AsSpan(off2 + NativePacker.OverlayHeader.Size, NativePacker.OverlayHeader.PolyKdfSize).ToArray();
        prog1.SequenceEqual(prog2).ShouldBeFalse("Each packed build must receive a fresh randomized 64-byte KDF program.");

        // Decrypt overlay #1 using ReconstructKey + full 196-byte AAD (header[0..132] || polyProgram[0..64]).
        var hdrAndProg = b1.AsSpan(off1, NativePacker.OverlayHeader.Size + NativePacker.OverlayHeader.PolyKdfSize);
        var bindingHash = NativePacker.ComputeHostBindingHash(b1.AsSpan(0, off1));
        var key = NativePacker.ReconstructKey(hdrAndProg, bindingHash);
        var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdrAndProg[NativePacker.OverlayHeader.PayloadLengthOffset..]);
        var nonce = hdrAndProg.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize).ToArray();
        var tag = hdrAndProg.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize).ToArray();
        var aad = new byte[NativePacker.OverlayHeader.AadSize + NativePacker.OverlayHeader.PolyKdfSize];
        hdrAndProg[..NativePacker.OverlayHeader.AadSize].CopyTo(aad);
        prog1.CopyTo(aad.AsSpan(NativePacker.OverlayHeader.AadSize));
        var cipher = b1.AsSpan(off1 + NativePacker.OverlayHeader.Size + NativePacker.OverlayHeader.PolyKdfSize, payloadLen).ToArray();
        var plain = new byte[payloadLen];
        using (var aes = new AesGcm(key, NativePacker.OverlayHeader.TagSize))
            aes.Decrypt(nonce, cipher, tag, plain, aad);

        plain[0].ShouldBe((byte)'M');
        plain[1].ShouldBe((byte)'Z');

        // Tampering with 1 bit in the 64-byte KDF program must fail AES-GCM authentication!
        var tamperedAad = (byte[])aad.Clone();
        tamperedAad[NativePacker.OverlayHeader.AadSize + 7] ^= 0x01;
        Should.Throw<AuthenticationTagMismatchException>(() =>
        {
            using var aes2 = new AesGcm(key, NativePacker.OverlayHeader.TagSize);
            aes2.Decrypt(nonce, cipher, tag, new byte[payloadLen], tamperedAad);
        });
    }

    [Fact]
    public async Task NativeVm_StripsManagedInterpreterLoopAndBytecode_AndExecutesLiveWhenHostSupportsOnv1()
    {
        const string source = """
            using System;

            public sealed class Counter
            {
                public int Value;
                public Counter(int seed)
                {
                    Value = seed * 2 + 5;
                }
                public int AddLoop(int n)
                {
                    int acc = Value;
                    for (int i = 1; i <= n; i++)
                        acc += i * 3;
                    Value = acc;
                    return acc;
                }
            }

            public static class NativeVmWorkload
            {
                public static int TryCatchFinallyFilter(int x)
                {
                    int log = 0;
                    try
                    {
                        try
                        {
                            log += 1;
                            if (x == 0)
                                throw new InvalidOperationException("zero");
                            return 100 / x;
                        }
                        finally
                        {
                            log += 10;
                        }
                    }
                    catch (InvalidOperationException ex) when (ex.Message == "zero")
                    {
                        log += 100;
                    }
                    return log;
                }

                public static int MutateByRef(ref int x, int delta)
                {
                    int before = x;
                    x = x + delta;
                    return before;
                }
            }

            public static class Program
            {
                public static int Main()
                {
                    var c = new Counter(10);
                    int looped = c.AddLoop(4); // (25) + 3*(1+2+3+4)=55
                    int eh = NativeVmWorkload.TryCatchFinallyFilter(0); // 1 + 10 + 100 = 111
                    int ok = NativeVmWorkload.TryCatchFinallyFilter(5); // 20
                    int v = 7;
                    int before = NativeVmWorkload.MutateByRef(ref v, 15);
                    Console.WriteLine($"NATIVE_VM={looped}|{eh}|{ok}|{before}|{v}");
                    return 0;
                }
            }
            """;

        var rid = CurrentNativeHostRid();
        var inDir = Path.Combine(_dir, "nvm-in");
        var outDir = Path.Combine(_dir, "nvm-out");
        Directory.CreateDirectory(inDir);
        Directory.CreateDirectory(outDir);

        var input = CoreServicesTestSupport.CompileExe(inDir, "NativeVmApp", source);
        var output = Path.Combine(outDir, "NativeVmApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Virtualization.Enabled = true;
        settings.Virtualization.NativeVm = true;
        settings.Packing.Enabled = true;
        settings.Packing.Rid = rid;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var res = await service.ObfuscateAsync(input, output, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var packedPath = NativePacker.OutputPathFor(output, rid);
        var packed = await File.ReadAllBytesAsync(packedPath);
        var overlayOff = FindOverlayOffset(packed);
        overlayOff.ShouldBeGreaterThan(0);

        var hdrAndProg = packed.AsSpan(overlayOff, NativePacker.OverlayHeader.Size + NativePacker.OverlayHeader.PolyKdfSize);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(hdrAndProg[NativePacker.OverlayHeader.FlagsOffset..]);
        (flags & NativePacker.OverlayHeader.FlagNativeVm).ShouldBe(NativePacker.OverlayHeader.FlagNativeVm);
        (flags & NativePacker.OverlayHeader.FlagPolyKdf).ShouldBe(NativePacker.OverlayHeader.FlagPolyKdf);

        // Decrypt overlay and verify ONV1 native VM record precedes the managed PE,
        // and the inner managed PE has ZERO interpreter switch loop and ZERO VM bytecode RVA blobs!
        var bindingHash = NativePacker.ComputeHostBindingHash(packed.AsSpan(0, overlayOff));
        var key = NativePacker.ReconstructKey(hdrAndProg, bindingHash);
        var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdrAndProg[NativePacker.OverlayHeader.PayloadLengthOffset..]);
        var nonce = hdrAndProg.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize);
        var tag = hdrAndProg.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize);
        var aad = new byte[NativePacker.OverlayHeader.AadSize + NativePacker.OverlayHeader.PolyKdfSize];
        hdrAndProg[..NativePacker.OverlayHeader.AadSize].CopyTo(aad);
        hdrAndProg.Slice(NativePacker.OverlayHeader.Size, NativePacker.OverlayHeader.PolyKdfSize)
            .CopyTo(aad.AsSpan(NativePacker.OverlayHeader.AadSize));
        var cipher = packed.AsSpan(overlayOff + NativePacker.OverlayHeader.Size + NativePacker.OverlayHeader.PolyKdfSize, payloadLen);
        var plain = new byte[payloadLen];
        using (var aes = new AesGcm(key, NativePacker.OverlayHeader.TagSize))
            aes.Decrypt(nonce, cipher, tag, plain, aad);

        // Verify ONV1 header at start of decrypted overlay.
        BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(0, 4)).ShouldBe(NativeVmPayload.Magic);
        BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(4, 4)).ShouldBe(NativeVmPayload.Version);
        var onv1Size = (int)BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(8, 4));
        onv1Size.ShouldBeGreaterThan(NativeVmPayload.HeaderSize);
        onv1Size.ShouldBeLessThan(plain.Length);

        var innerPe = plain.AsSpan(onv1Size).ToArray();
        innerPe[0].ShouldBe((byte)'M');
        innerPe[1].ShouldBe((byte)'Z');

        using (var mod = ModuleDefMD.Load(innerPe))
        {
            var vmType = mod.Types.Single(t => t.FullName == "Obfy.Runtime.Vm");
            var runMethod = vmType.FindMethod("Run").ShouldNotBeNull();

            // Zero switch instruction in Vm.Run (pure 4-instruction native bridge stub!).
            runMethod.Body.Instructions.Any(i => i.OpCode == OpCodes.Switch).ShouldBeFalse(
                "NativeVm must strip the managed interpreter switch loop from Obfy.Runtime.Vm.Run.");
            runMethod.Body.Instructions.Count.ShouldBeLessThanOrEqualTo(6);

            // Zero VM bytecode / opMap / xorKey / starts / ehTable RVA fields in the managed PE!
            var fieldNames = vmType.Fields.Select(f => f.Name.String).ToList();
            fieldNames.ShouldNotContain("rva_code");
            fieldNames.ShouldNotContain("rva_opMap");
            fieldNames.ShouldNotContain("rva_xorKey");
            fieldNames.ShouldNotContain("rva_starts");
            fieldNames.ShouldNotContain("rva_ehTable");
        }

        // Execute live when the native host binary includes vm_core.c (always true in CI across all RIDs!).
        if (HostBinaryHasNativeVmSupport(rid))
        {
            var (exit, stdout, stderr) = RunProcess(packedPath);
            exit.ShouldBe(0, $"stdout={stdout}\nstderr={stderr}");
            stdout.ShouldContain("NATIVE_VM=55|111|20|7|22");
        }
    }
}
