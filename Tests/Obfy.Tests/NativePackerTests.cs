using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Models;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public class NativePackerTests
{
    [Fact]
    public void Pack_ReplacesManagedPe_WithNativeHostAndOverlay()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToExe("public static class Program { public static int Main() => 11; }", dir, "PackApp");
            var output = Path.Combine(dir, "PackApp.obf.exe");
            File.Copy(input, output);

            NativePacker.Pack(output, PackingSettings(), input).ShouldBe(output);

            File.Exists(output).ShouldBeTrue();
            File.Exists(ManagedLauncherPacker.LauncherPathFor(output)).ShouldBeFalse();
            File.Exists(NativePacker.RuntimeConfigPathFor(output)).ShouldBeTrue();

            var bytes = File.ReadAllBytes(output);
            bytes.AsSpan().IndexOf(NativePacker.Magic).ShouldBeGreaterThanOrEqualTo(0);
            var json = File.ReadAllText(NativePacker.RuntimeConfigPathFor(output));
            json.ShouldContain("\"rollForward\": \"LatestMinor\"");
            json.ShouldContain("\"name\": \"Microsoft.NETCore.App\"");

            using (var pe = new PEReader(new MemoryStream(bytes)))
            {
                pe.PEHeaders.CorHeader.ShouldBeNull();
            }

            Should.Throw<BadImageFormatException>(() => ModuleDefMD.Load(bytes));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_LibraryWithoutEntryPoint_LeavesManagedPe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-lib-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToAssembly("public static class Lib { public static int Get() => 1; }", dir, "Lib");
            var output = Path.Combine(dir, "Lib.obf.dll");
            File.Copy(input, output);

            var ex = Should.Throw<InvalidOperationException>(() => NativePacker.Pack(output, PackingSettings(), input));
            ex.Message.ShouldContain("entry point");
            ex.Message.ShouldNotContain("Packing failed:");

            using var module = ModuleDefMD.Load(output);
            module.EntryPoint.ShouldBeNull();
            module.Types.ShouldContain(t => t.Name == "Lib");
            File.Exists(NativePacker.RuntimeConfigPathFor(output)).ShouldBeFalse();
            File.Exists(output + ".obfypack").ShouldBeFalse();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_SameInputSettings_UsesAFreshKey_NotTheCacheDigest()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-ident-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToExe("public static class Program { public static int Main() => 11; }", dir, "IdentApp");
            var managed = File.ReadAllBytes(input);
            var settings = PackingSettings();
            var output1 = Path.Combine(dir, "IdentA.exe");
            var output2 = Path.Combine(dir, "IdentB.exe");
            File.WriteAllBytes(output1, managed);
            File.WriteAllBytes(output2, managed);

            NativePacker.Pack(output1, settings, input);
            NativePacker.Pack(output2, settings, input);

            var packed1 = File.ReadAllBytes(output1);
            var packed2 = File.ReadAllBytes(output2);
            var cacheHex = IncrementalCache.ComputeKey(input, settings);
            var key1 = ReadOverlayKey(packed1);
            var key2 = ReadOverlayKey(packed2);
            var key1Hex = Convert.ToHexString(key1);
            var key2Hex = Convert.ToHexString(key2);
            key1Hex.ShouldNotBe(cacheHex);
            key2Hex.ShouldNotBe(cacheHex);
            key1Hex.ShouldNotBe(key2Hex);
            packed1.AsSpan().IndexOf(key1).ShouldBe(-1, "raw AES key must not appear verbatim in packed output");
            packed2.AsSpan().IndexOf(key2).ShouldBe(-1, "raw AES key must not appear verbatim in packed output");
            DecryptOverlay(packed1).ShouldBe(managed);
            DecryptOverlay(packed2).ShouldBe(managed);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_DifferentInput_ProducesDifferentCiphertext()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-diff-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var inputA = CompileToExe("public static class Program { public static int Main() => 11; }", dir, "DiffA");
            var inputB = CompileToExe("public static class Program { public static int Main() => 12; }", dir, "DiffB");
            var outputA = Path.Combine(dir, "DiffA.obf.exe");
            var outputB = Path.Combine(dir, "DiffB.obf.exe");
            File.Copy(inputA, outputA);
            File.Copy(inputB, outputB);
            var settings = PackingSettings();

            NativePacker.Pack(outputA, settings, inputA);
            NativePacker.Pack(outputB, settings, inputB);

            OverlayAfterMagic(File.ReadAllBytes(outputA))
                .ShouldNotBe(OverlayAfterMagic(File.ReadAllBytes(outputB)));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_CopiesSubsystemFromManagedPe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-gui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToExe(
                "public static class Program { public static int Main() => 11; }",
                dir,
                "GuiApp",
                OutputKind.WindowsApplication);
            var output = Path.Combine(dir, "GuiApp.obf.exe");
            File.Copy(input, output);

            using (var managedPe = new PEReader(new MemoryStream(File.ReadAllBytes(output))))
            {
                managedPe.PEHeaders.PEHeader.ShouldNotBeNull();
                managedPe.PEHeaders.PEHeader!.Subsystem.ShouldBe(Subsystem.WindowsGui);
            }

            NativePacker.Pack(output, PackingSettings(), input);

            using var packedPe = new PEReader(new MemoryStream(File.ReadAllBytes(output)));
            packedPe.PEHeaders.PEHeader.ShouldNotBeNull();
            packedPe.PEHeaders.PEHeader!.Subsystem.ShouldBe(Subsystem.WindowsGui);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_OverlayAtPatchedOffset_RoundTripsAesGcmWithMaskedKeyAndAad()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-overlay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToExe("public static class Program { public static int Main() => 11; }", dir, "OverlayApp");
            var output = Path.Combine(dir, "OverlayApp.obf.exe");
            File.Copy(input, output);
            var managed = File.ReadAllBytes(output);
            var settings = PackingSettings();

            NativePacker.Pack(output, settings, input);

            using var stubStream = typeof(NativePacker).Assembly.GetManifestResourceStream(NativePacker.EmbeddedName);
            stubStream.ShouldNotBeNull();
            var stub = new byte[stubStream!.Length];
            stubStream.ReadExactly(stub);

            var sentinelAt = stub.AsSpan().IndexOf(NativePacker.Sentinel);
            sentinelAt.ShouldBeGreaterThanOrEqualTo(0);

            var packed = File.ReadAllBytes(output);
            var overlayOffset = (int)BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(sentinelAt));
            overlayOffset.ShouldBe(stub.Length);
            packed.AsSpan(overlayOffset, NativePacker.Magic.Length).SequenceEqual(NativePacker.Magic).ShouldBeTrue();

            var header = packed.AsSpan(overlayOffset, NativePacker.OverlayHeader.Size);
            BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.VersionOffset..])
                .ShouldBe(NativePacker.OverlayHeader.Version);
            BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.HeaderSizeOffset..])
                .ShouldBe((uint)NativePacker.OverlayHeader.Size);
            BinaryPrimitives.ReadUInt32LittleEndian(header[NativePacker.OverlayHeader.FlagsOffset..])
                .ShouldBe(NativePacker.OverlayHeader.FlagAesGcm | NativePacker.OverlayHeader.FlagVerifyRuntimeConfig);
            var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(
                header[NativePacker.OverlayHeader.PayloadLengthOffset..]);
            payloadLength.ShouldBe((uint)managed.Length);

            var expectedCfgSha = SHA256.HashData(File.ReadAllBytes(NativePacker.RuntimeConfigPathFor(output)));
            header.Slice(NativePacker.OverlayHeader.RuntimeConfigSha256Offset, NativePacker.OverlayHeader.HashSize)
                .SequenceEqual(expectedCfgSha)
                .ShouldBeTrue();

            var bindingHash = NativePacker.ComputeHostBindingHash(packed);
            var key = NativePacker.ReconstructKey(header, bindingHash);
            var cacheHex = IncrementalCache.ComputeKey(input, settings);
            Convert.ToHexString(key).ShouldNotBe(cacheHex);
            packed.AsSpan().IndexOf(key).ShouldBe(-1, "raw AES key must not appear verbatim in packed output");
            IncrementalCache.Write(input, output, settings);
            using (var entry = System.Text.Json.JsonDocument.Parse(File.ReadAllText(IncrementalCache.CachePath(output))))
                entry.RootElement.GetProperty("key").GetString().ShouldBe(cacheHex);

            var nonce = header.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize);
            var tag = header.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize);
            var aad = header[..NativePacker.OverlayHeader.AadSize];
            var ciphertext = packed.AsSpan(overlayOffset + NativePacker.OverlayHeader.Size, (int)payloadLength);
            var plaintext = new byte[ciphertext.Length];

            using var aes = new AesGcm(key, NativePacker.OverlayHeader.TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            plaintext.ShouldBe(managed);

            NativePacker.LooksLikePackedHost(output).ShouldBeTrue();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_TargetFrameworkAttribute_WritesThatTfm()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-tfm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            const string source = """
                [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
                public static class Program { public static int Main() => 11; }
                """;
            var input = CompileToExe(source, dir, "TfmApp");
            var output = Path.Combine(dir, "TfmApp.obf.exe");
            File.Copy(input, output);

            NativePacker.Pack(output, PackingSettings(), input);

            var json = File.ReadAllText(NativePacker.RuntimeConfigPathFor(output));
            json.ShouldContain("\"tfm\": \"net8.0\"");
            json.ShouldContain("\"version\": \"8.0.0\"");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_WithoutTargetFrameworkAttribute_UsesFrameworkReferenceNotHost()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-ref-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToExe("public static class Program { public static int Main() => 11; }", dir, "RefApp");
            var stripped = Path.Combine(dir, "RefApp.stripped.exe");
            using (var module = ModuleDefMD.Load(input))
            {
                var assembly = module.Assembly;
                assembly.ShouldNotBeNull();
                for (var i = assembly.CustomAttributes.Count - 1; i >= 0; i--)
                {
                    if (assembly.CustomAttributes[i].TypeFullName == "System.Runtime.Versioning.TargetFrameworkAttribute")
                        assembly.CustomAttributes.RemoveAt(i);
                }

                var updated = false;
                var names = new List<string>();
                foreach (var reference in module.GetAssemblyRefs())
                {
                    names.Add(reference.Name.String);
                    if (reference.Name == "System.Runtime" || reference.Name == "System.Private.CoreLib")
                    {
                        reference.Version = new Version(8, 0, 0, 0);
                        updated = true;
                    }
                }

                updated.ShouldBeTrue(string.Join(", ", names));
                module.Write(stripped);
            }

            var output = Path.Combine(dir, "RefApp.obf.exe");
            File.Copy(stripped, output);
            NativePacker.Pack(output, PackingSettings(), stripped);

            var json = File.ReadAllText(NativePacker.RuntimeConfigPathFor(output));
            json.ShouldContain("\"tfm\": \"net8.0\"");
            json.ShouldContain("\"version\": \"8.0.0\"");
            if (Environment.Version.Major != 8)
                json.ShouldNotContain($"\"tfm\": \"net{Environment.Version.Major}.0\"");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void LooksLikePackedHost_RejectsManagedPe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-looks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToExe("public static class Program { public static int Main() => 11; }", dir, "LooksApp");
            NativePacker.LooksLikePackedHost(input).ShouldBeFalse();
            File.WriteAllBytes(Path.Combine(dir, "dummy"), [5, 6, 7, 8]);
            NativePacker.LooksLikePackedHost(Path.Combine(dir, "dummy")).ShouldBeFalse();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void LooksLikePackedHost_ValidatesHeaderFields_AndHandlesChunkBoundaries()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-bounds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // Bare MZ + OBP1 without a full valid header must be rejected.
            var barePath = Path.Combine(dir, "bare.exe");
            var bare = new byte[16];
            bare[0] = (byte)'M';
            bare[1] = (byte)'Z';
            NativePacker.Magic.CopyTo(bare.AsSpan(4));
            File.WriteAllBytes(barePath, bare);
            NativePacker.LooksLikePackedHost(barePath).ShouldBeFalse();

            // Valid header whose payload_length exceeds remaining file bytes must be rejected.
            var truncatedPath = Path.Combine(dir, "trunc.exe");
            var header = NativePacker.BuildHeader(
                payloadLength: 64,
                nonce: new byte[NativePacker.OverlayHeader.NonceSize],
                shareA: new byte[NativePacker.OverlayHeader.KeySize],
                shareB: new byte[NativePacker.OverlayHeader.KeySize],
                tfmMajor: NativePacker.MinPayloadMajor);
            var trunc = new byte[4 + header.Length + 16];
            trunc[0] = (byte)'M';
            trunc[1] = (byte)'Z';
            header.CopyTo(trunc, 4);
            File.WriteAllBytes(truncatedPath, trunc);
            NativePacker.LooksLikePackedHost(truncatedPath).ShouldBeFalse();

            // Bad version / flags / headerSize / tfmMajor must be rejected even when payload length fits.
            foreach (var (offset, badValue) in new[]
                     {
                         (NativePacker.OverlayHeader.VersionOffset, 1u),
                         (NativePacker.OverlayHeader.HeaderSizeOffset, 72u),
                         (NativePacker.OverlayHeader.FlagsOffset, 1u),
                         (NativePacker.OverlayHeader.TfmMajorOffset, 7u),
                         (NativePacker.OverlayHeader.PayloadLengthOffset, 0u)
                     })
            {
                var badHeader = header.ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(badHeader.AsSpan(offset), badValue);
                var badFile = new byte[4 + badHeader.Length + 64];
                badFile[0] = (byte)'M';
                badFile[1] = (byte)'Z';
                badHeader.CopyTo(badFile, 4);
                var badPath = Path.Combine(dir, $"bad_{offset}.exe");
                File.WriteAllBytes(badPath, badFile);
                NativePacker.LooksLikePackedHost(badPath).ShouldBeFalse($"offset {offset} = {badValue} must be rejected");
            }

            // Minimal valid packed file (2-byte MZ + 148-byte header + 1-byte payload) must be accepted.
            var minimalHeader = NativePacker.BuildHeader(
                payloadLength: 1,
                nonce: new byte[NativePacker.OverlayHeader.NonceSize],
                shareA: new byte[NativePacker.OverlayHeader.KeySize],
                shareB: new byte[NativePacker.OverlayHeader.KeySize],
                tfmMajor: NativePacker.MinPayloadMajor);
            var minimalFile = new byte[2 + NativePacker.OverlayHeader.Size + 1];
            minimalFile[0] = (byte)'M';
            minimalFile[1] = (byte)'Z';
            minimalHeader.CopyTo(minimalFile, 2);
            var minimalPath = Path.Combine(dir, "minimal.exe");
            File.WriteAllBytes(minimalPath, minimalFile);
            NativePacker.LooksLikePackedHost(minimalPath).ShouldBeTrue(
                "minimal 2 + OverlayHeader.Size + 1 packed file must be accepted");

            // Header straddling the 64 KiB streaming boundary (offsets 64 KiB - 2 .. 64 KiB + 4,
            // covering buffer indices 65534..65536 and the next chunk's start) and 1 MiB boundary must be accepted.
            var boundaryOffsets = Enumerable.Range(64 * 1024 - 2, 7)
                .Append(1024 * 1024 - 2);
            foreach (var boundaryOffset in boundaryOffsets)
            {
                var boundaryPath = Path.Combine(dir, $"boundary_{boundaryOffset}.exe");
                var buf = new byte[boundaryOffset + header.Length + 64];
                buf[0] = (byte)'M';
                buf[1] = (byte)'Z';
                header.CopyTo(buf, boundaryOffset);
                File.WriteAllBytes(boundaryPath, buf);
                NativePacker.LooksLikePackedHost(boundaryPath).ShouldBeTrue(
                    $"valid overlay starting at {boundaryOffset} must not fail on chunk boundary");
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Pack_TamperedCiphertextOrHeader_FailsGcmAuthenticationAndRefusesBoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-native-pack-aead-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = CompileToExe("public static class Program { public static int Main() => 11; }", dir, "AeadApp");
            var output = Path.Combine(dir, "AeadApp.obf.exe");
            File.Copy(input, output);
            NativePacker.Pack(output, PackingSettings(), input);

            var packed = File.ReadAllBytes(output);
            var overlayOffset = OverlayMagicIndex(packed);

            // 1. Flip one bit in ciphertext -> managed AesGcm throws AuthenticationTagMismatchException.
            var tamperedCipher = packed.ToArray();
            tamperedCipher[overlayOffset + NativePacker.OverlayHeader.Size + 8] ^= 0x01;
            Should.Throw<AuthenticationTagMismatchException>(() => DecryptOverlay(tamperedCipher));

            // 2. Flip one bit in AAD header fields (tfm_major, nonce, shareA, shareB, runtimeconfig_sha256) or tag -> all fail auth.
            var offsetsToTamper = new[]
            {
                NativePacker.OverlayHeader.TfmMajorOffset,
                NativePacker.OverlayHeader.NonceOffset,
                NativePacker.OverlayHeader.KeyShareAOffset,
                NativePacker.OverlayHeader.KeyShareBOffset,
                NativePacker.OverlayHeader.RuntimeConfigSha256Offset,
                NativePacker.OverlayHeader.TagOffset,
                NativePacker.OverlayHeader.Size + 8 // ciphertext
            };

            foreach (var relOffset in offsetsToTamper)
            {
                var mutated = packed.ToArray();
                mutated[overlayOffset + relOffset] ^= 0x01;
                Should.Throw<AuthenticationTagMismatchException>(() => DecryptOverlay(mutated));

                if (OperatingSystem.IsWindows())
                {
                    File.WriteAllBytes(output, mutated);
                    var start = new System.Diagnostics.ProcessStartInfo(output)
                    {
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc = System.Diagnostics.Process.Start(start)!;
                    var stderr = proc.StandardError.ReadToEnd();
                    proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(15000).ShouldBeTrue();
                    proc.ExitCode.ShouldBe(1, $"tampered offset {relOffset} must fail boot");
                    stderr.ShouldContain("invalid payload");
                }
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static ObfySettings PackingSettings() => new()
    {
        Level = ObfuscationLevel.Custom,
        StringEncryption = { Enabled = false },
        SymbolRenaming = { Enabled = false, PreservePublicApi = true },
        Packing = { Enabled = true }
    };

    private static string CompileToAssembly(string source, string dir, string assemblyName)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var path = Path.Combine(dir, assemblyName + ".dll");
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static string CompileToExe(
        string source, string dir, string assemblyName, OutputKind outputKind = OutputKind.ConsoleApplication)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { tree },
            references,
            new CSharpCompilationOptions(outputKind));

        var path = Path.Combine(dir, assemblyName + ".exe");
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static byte[] OverlayAfterMagic(byte[] packed)
    {
        var index = packed.AsSpan().IndexOf(NativePacker.Magic);
        index.ShouldBeGreaterThanOrEqualTo(0);
        return packed[(index + NativePacker.Magic.Length)..];
    }

    private static byte[] ReadOverlayKey(byte[] packed)
    {
        var index = OverlayMagicIndex(packed);
        var bindingHash = NativePacker.ComputeHostBindingHash(packed);
        return NativePacker.ReconstructKey(packed.AsSpan(index, NativePacker.OverlayHeader.Size), bindingHash);
    }

    private static byte[] DecryptOverlay(byte[] packed)
    {
        var index = OverlayMagicIndex(packed);
        var header = packed.AsSpan(index, NativePacker.OverlayHeader.Size);
        var bindingHash = NativePacker.ComputeHostBindingHash(packed);
        var key = NativePacker.ReconstructKey(header, bindingHash);
        var nonce = header.Slice(NativePacker.OverlayHeader.NonceOffset, NativePacker.OverlayHeader.NonceSize);
        var tag = header.Slice(NativePacker.OverlayHeader.TagOffset, NativePacker.OverlayHeader.TagSize);
        var aad = header[..NativePacker.OverlayHeader.AadSize];
        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(
            header[NativePacker.OverlayHeader.PayloadLengthOffset..]);
        var ciphertext = packed.AsSpan(index + NativePacker.OverlayHeader.Size, (int)payloadLength);
        var plaintext = new byte[(int)payloadLength];
        using var aes = new AesGcm(key, NativePacker.OverlayHeader.TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return plaintext;
    }

    private static int OverlayMagicIndex(byte[] packed)
    {
        var index = packed.AsSpan().IndexOf(NativePacker.Magic);
        index.ShouldBeGreaterThanOrEqualTo(0);
        return index;
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, true); } catch { /* ignore */ }
    }
}
