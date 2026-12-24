using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using Autofac;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Runtime;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Method encryption XORs IL in the PE and decrypts it from the module initializer when
/// <c>Marshal.GetHINSTANCE</c> is a real base. A stream load reports -1 and the initializer
/// returns, so packing has to decrypt the image before <c>LoadFromStream</c>.
/// </summary>
public class MethodImageDecryptorTests
{
    [Fact]
    public void Magic_MatchesTheBlobTheEncryptorWrites()
    {
        MethodImageDecryptor.Magic.ToArray().ShouldBe(MethodEncryptionMetadata.Magic.ToArray());
        MethodImageDecryptor.MagicLength.ShouldBe(MethodEncryptionMetadata.MagicLength);
        MethodImageDecryptor.HeaderBytes.ShouldBe(MethodEncryptionMetadata.HeaderBytes);
        MethodImageDecryptor.EntryBytes.ShouldBe(MethodEncryptionMetadata.EntryBytes);
        MethodImageDecryptor.KeyOffset.ShouldBe(MethodEncryptionMetadata.KeyOffset);
        MethodImageDecryptor.FormatVersion.ShouldBe(MethodEncryptionMetadata.FormatVersion);
        MethodImageDecryptor.V2HeaderSize.ShouldBe(MethodEncryptionMetadata.V2HeaderSize);
        MethodImageDecryptor.V2EntrySize.ShouldBe(MethodEncryptionMetadata.V2EntrySize);
        MethodImageDecryptor.TableNonceLo.ShouldBe(MethodEncryptionMetadata.TableNonceLo);
        MethodImageDecryptor.TableNonceHi.ShouldBe(MethodEncryptionMetadata.TableNonceHi);
    }

    [Fact]
    public void Decrypt_LeavesAnImageWithNoBlobAlone()
    {
        var bytes = new byte[] { 0x4D, 0x5A, 0x00, 0x01 };
        MethodImageDecryptor.Decrypt(bytes);
        bytes.ShouldBe(new byte[] { 0x4D, 0x5A, 0x00, 0x01 });
    }

    [Fact]
    public async Task Decrypt_LetsAStreamLoadRun_AndASecondPassDoesNotXorAgain()
    {
        const string source = """
            public static class Lib
            {
                public static int Get()
                {
                    int x = 7;
                    x = x + 35;
                    return x;
                }
            }
            """;

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-method-image-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = Compile(source, dir, "MethodImageLib");
            var output = Path.Combine(dir, "MethodImageLib.obf.dll");
            var (processor, pipeline) = CreatePipeline();
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = false },
                SymbolRenaming = { Enabled = false, PreservePublicApi = true },
                Protection = { MethodEncryption = true }
            };
            var context = await processor.LoadAsync(input, settings);
            var result = await pipeline.ExecuteAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            await processor.SaveAsync(context, output);

            var buildParams = context.MethodEncryptionParams.ShouldNotBeNull();
            var magic = buildParams.GetMagicCopy();
            var keyMask = buildParams.GetKeyMaskCopy();
            var encrypted = File.ReadAllBytes(output);
            var once = encrypted.ToArray();
            MethodImageDecryptor.Decrypt(once, magic, buildParams.TableNonceLo, buildParams.TableNonceHi, keyMask);
            once.SequenceEqual(encrypted).ShouldBeFalse("the decryptor should undo the method-body stream cipher");
            InvokeFromStream(once.ToArray()).ShouldBe(42);

            var twice = once.ToArray();
            MethodImageDecryptor.Decrypt(twice, magic, buildParams.TableNonceLo, buildParams.TableNonceHi, keyMask);
            twice.SequenceEqual(once).ShouldBeTrue("a second pass must leave the plaintext image alone");
            InvokeFromStream(twice).ShouldBe(42);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp */ }
        }
    }

    [Fact]
    public async Task Decrypt_DuplicateMagicMarker_ThrowsInvalidOperationException()
    {
        const string source = """
            public static class Lib
            {
                public static int Get()
                {
                    int x = 7;
                    x = x + 35;
                    return x;
                }
            }
            """;

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-method-dup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = Compile(source, dir, "DupMagicLib");
            var output = Path.Combine(dir, "DupMagicLib.obf.dll");
            var (processor, pipeline) = CreatePipeline();
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = false },
                SymbolRenaming = { Enabled = false, PreservePublicApi = true },
                Protection = { MethodEncryption = true }
            };
            var context = await processor.LoadAsync(input, settings);
            var result = await pipeline.ExecuteAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            await processor.SaveAsync(context, output);

            var buildParams = context.MethodEncryptionParams.ShouldNotBeNull();
            var magic = buildParams.GetMagicCopy();
            var keyMask = buildParams.GetKeyMaskCopy();
            var encrypted = File.ReadAllBytes(output);
            var extended = new byte[encrypted.Length + MethodImageDecryptor.MagicLength + MethodImageDecryptor.HeaderBytes];
            Buffer.BlockCopy(encrypted, 0, extended, 0, encrypted.Length);
            magic.CopyTo(extended.AsSpan(encrypted.Length));

            var ex = Should.Throw<InvalidOperationException>(() =>
                MethodImageDecryptor.Decrypt(extended, magic, buildParams.TableNonceLo, buildParams.TableNonceHi, keyMask));
            ex.Message.ShouldContain("more than once");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp */ }
        }
    }

    [Fact]
    public async Task Decrypt_RvaInVirtualTailBeyondRawSize_ThrowsInvalidOperationException()
    {
        const string source = """
            public static class Lib
            {
                public static int Get()
                {
                    int x = 7;
                    x = x + 35;
                    return x;
                }
            }
            """;

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-method-vtail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = Compile(source, dir, "VirtTailLib");
            var output = Path.Combine(dir, "VirtTailLib.obf.dll");
            var (processor, pipeline) = CreatePipeline();
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = false },
                SymbolRenaming = { Enabled = false, PreservePublicApi = true },
                Protection = { MethodEncryption = true }
            };
            var context = await processor.LoadAsync(input, settings);
            var result = await pipeline.ExecuteAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            await processor.SaveAsync(context, output);

            var buildParams = context.MethodEncryptionParams.ShouldNotBeNull();
            var magic = buildParams.GetMagicCopy();
            var keyMask = buildParams.GetKeyMaskCopy();
            var pe = File.ReadAllBytes(output);
            var lfanew = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(0x3C));
            var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(lfanew + 20));
            var firstSection = lfanew + 24 + sizeOfOptional;
            var virtAddr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(firstSection + 12));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(firstSection + 16));
            // Grow VirtualSize past RawSize so an RVA in [virtAddr + rawSize, virtAddr + virtSize) exists only virtually.
            BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(firstSection + 8), rawSize + 0x200u);

            var magicAt = pe.AsSpan().IndexOf(magic);
            magicAt.ShouldBeGreaterThanOrEqualTo(0);
            PatchV2FirstEntryRva(pe, magicAt, buildParams.TableNonceLo, buildParams.TableNonceHi, keyMask, (_, _, _) => virtAddr + rawSize + 4u);

            var ex = Should.Throw<InvalidOperationException>(() =>
                MethodImageDecryptor.Decrypt(pe, magic, buildParams.TableNonceLo, buildParams.TableNonceHi, keyMask));
            ex.Message.ShouldContain("Could not map method RVA");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp */ }
        }
    }

    [Fact]
    public async Task Decrypt_MethodBodySpanningPastSectionRawSize_ThrowsInvalidOperationException()
    {
        const string source = """
            public static class Lib
            {
                public static int Get()
                {
                    int x = 7;
                    x = x + 35;
                    return x;
                }
            }
            """;

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-method-rawspan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = Compile(source, dir, "RawSpanLib");
            var output = Path.Combine(dir, "RawSpanLib.obf.dll");
            var (processor, pipeline) = CreatePipeline();
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = false },
                SymbolRenaming = { Enabled = false, PreservePublicApi = true },
                Protection = { MethodEncryption = true }
            };
            var context = await processor.LoadAsync(input, settings);
            var result = await pipeline.ExecuteAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            await processor.SaveAsync(context, output);

            var buildParams = context.MethodEncryptionParams.ShouldNotBeNull();
            var magic = buildParams.GetMagicCopy();
            var keyMask = buildParams.GetKeyMaskCopy();
            var pe = File.ReadAllBytes(output);
            var lfanew = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(0x3C));
            var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(lfanew + 20));
            var firstSection = lfanew + 24 + sizeOfOptional;
            var virtAddr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(firstSection + 12));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(firstSection + 16));
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(firstSection + 20));
            rawSize.ShouldBeGreaterThan(2u);

            var magicAt = pe.AsSpan().IndexOf(magic);
            magicAt.ShouldBeGreaterThanOrEqualTo(0);
            PatchV2FirstEntryRva(pe, magicAt, buildParams.TableNonceLo, buildParams.TableNonceHi, keyMask, (_, headerSize, ilSize) =>
            {
                (headerSize + ilSize).ShouldBeGreaterThan(2);
                // Keep the full body within pe.Length so only the section RawSize bound triggers.
                ((long)rawPtr + rawSize - 2 + headerSize + ilSize <= pe.Length).ShouldBeTrue();
                // Place the RVA 2 bytes before the section's RawSize ends so header + IL span past RawSize.
                return virtAddr + rawSize - 2u;
            });

            var ex = Should.Throw<InvalidOperationException>(() =>
                MethodImageDecryptor.Decrypt(pe, magic, buildParams.TableNonceLo, buildParams.TableNonceHi, keyMask));
            ex.Message.ShouldContain("Could not map method RVA");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp */ }
        }
    }

    private static void PatchV2FirstEntryRva(
        byte[] pe,
        int magicAt,
        uint tableNonceLo,
        uint tableNonceHi,
        byte[] keyMask,
        Func<uint, int, int, uint> nextRva)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(magicAt + MethodImageDecryptor.CountOffset));
        var formatVersion = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(magicAt + MethodImageDecryptor.FormatVersionOffset));
        formatVersion.ShouldBe(MethodImageDecryptor.FormatVersion);
        count.ShouldBeGreaterThan(0);

        var masterKey = new byte[MethodImageDecryptor.MasterKeySize];
        for (var k = 0; k < masterKey.Length; k++)
            masterKey[k] = (byte)(pe[magicAt + MethodImageDecryptor.MasterKeyOffset + k] ^ keyMask[k]);

        var tableStart = magicAt + MethodImageDecryptor.V2HeaderSize;
        var table = new byte[count * MethodImageDecryptor.V2EntrySize];
        for (var k = 0; k < table.Length; k++)
        {
            table[k] = (byte)(pe[tableStart + k] ^ MethodImageDecryptor.KeyStreamByte(
                masterKey, k, tableNonceLo, tableNonceHi));
        }

        var rva = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(0));
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(4));
        var ilSize = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0), nextRva(rva, headerSize, ilSize));

        for (var k = 0; k < table.Length; k++)
        {
            pe[tableStart + k] = (byte)(table[k] ^ MethodImageDecryptor.KeyStreamByte(
                masterKey, k, tableNonceLo, tableNonceHi));
        }
    }

    private static int InvokeFromStream(byte[] pe)
    {
        var alc = new AssemblyLoadContext($"method-image-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var type = alc.LoadFromStream(new MemoryStream(pe)).GetType("Lib");
            var method = type!.GetMethod("Get", BindingFlags.Public | BindingFlags.Static);
            return (int)method!.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    private static string Compile(string source, string dir, string assemblyName)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(dir, assemblyName + ".dll");
        using var stream = File.Create(path);
        var emit = compilation.Emit(stream);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static (IAssemblyProcessor Processor, IObfuscationPipeline Pipeline) CreatePipeline()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        var container = builder.Build();
        return (container.Resolve<IAssemblyProcessor>(), container.Resolve<IObfuscationPipeline>());
    }
}
