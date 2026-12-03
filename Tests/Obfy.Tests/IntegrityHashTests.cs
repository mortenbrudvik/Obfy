using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public class IntegrityHashTests
{
    [Fact]
    public void PatchIntegrityHash_StoresDigestThatMatchesZeroedFile()
    {
        var blob = new byte[AssemblyHashComputer.BlobSize];
        Buffer.BlockCopy(AssemblyHashComputer.Magic, 0, blob, 0, AssemblyHashComputer.Magic.Length);

        var file = new byte[256];
        new Random(1).NextBytes(file);
        Buffer.BlockCopy(blob, 0, file, 40, blob.Length);

        var path = Path.Combine(Path.GetTempPath(), $"obfy-hash-{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(path, file);
            AssemblyHashComputer.PatchIntegrityHash(path);

            var patched = File.ReadAllBytes(path);
            var offset = AssemblyHashComputer.FindHashOffset(patched);
            offset.ShouldBe(40 + AssemblyHashComputer.Magic.Length);

            var stored = patched.AsSpan(offset, AssemblyHashComputer.HashSize).ToArray();
            var recomputed = AssemblyHashComputer.ComputeIntegrityHash(patched, offset);
            stored.ShouldBe(recomputed);

            patched[0] ^= 0xFF;
            AssemblyHashComputer.ComputeIntegrityHash(patched, offset).ShouldNotBe(stored);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void TryGetStrongNameSignatureRange_RejectsOutOfRawSizeAndOverlappingClrHeader()
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(
            "SnRangeProbe",
            [CSharpSyntaxTree.ParseText("public static class C { public static int X() => 1; }")],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var ms = new MemoryStream();
        compilation.Emit(ms).Success.ShouldBeTrue();
        var pe = ms.ToArray();

        AssemblyHashComputer.TryGetStrongNameSignatureRange(pe, out _, out _).ShouldBeFalse("unsigned assembly");

        var lfanew = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(0x3C));
        var opt = lfanew + 24;
        var peMagic = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(opt));
        var dd = peMagic == 0x20B ? opt + 112 : opt + 96;
        var numSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(lfanew + 6));
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(lfanew + 20));
        var sectionStart = opt + sizeOfOptional;
        var comRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 14 * 8));

        // Find .text section and CLR header offset.
        var textVa = 0u;
        var textRawSize = 0u;
        var comOff = -1;
        for (var i = 0; i < numSections; i++)
        {
            var rec = sectionStart + i * 40;
            var va = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 12));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 16));
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 20));
            if (comRva >= va && comRva - va < rawSize)
            {
                textVa = va;
                textRawSize = rawSize;
                comOff = (int)(rawPtr + (comRva - va));
                break;
            }
        }
        comOff.ShouldBeGreaterThan(0);

        // 1. Out of section rawSize -> rejected.
        var outOfRaw = pe.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(outOfRaw.AsSpan(comOff + 32), textVa + textRawSize - 16);
        BinaryPrimitives.WriteUInt32LittleEndian(outOfRaw.AsSpan(comOff + 36), 64);
        AssemblyHashComputer.TryGetStrongNameSignatureRange(outOfRaw, out _, out _).ShouldBeFalse();

        // 2. Overlapping CLR header -> rejected.
        var overlap = pe.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(overlap.AsSpan(comOff + 32), comRva);
        BinaryPrimitives.WriteUInt32LittleEndian(overlap.AsSpan(comOff + 36), 128);
        AssemblyHashComputer.TryGetStrongNameSignatureRange(overlap, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void Magic_IsNotPlainAsciiFingerprint()
    {
        var ascii = System.Text.Encoding.ASCII.GetString(AssemblyHashComputer.Magic);
        ascii.ShouldNotContain("OBFY");
        AssemblyHashComputer.Magic.ShouldContain(b => b > 0x7F);
    }
}
