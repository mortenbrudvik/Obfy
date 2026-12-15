using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

public sealed class AntiTamperPePostProcessor : IPePostProcessor
{
    public int Order => 20;

    public void Process(string pePath, PipelineContext context)
    {
        if (context.AntiTamperMetadata is null)
            return;

        if (context.AntiTamperMetadata.InMemoryIlMethods.Count > 0)
            PatchInMemoryIlHash(pePath, context.AntiTamperMetadata);

        AssemblyHashComputer.PatchIntegrityHash(pePath);
    }

    private static void PatchInMemoryIlHash(string pePath, AntiTamperMetadata metadata)
    {
        var bytes = File.ReadAllBytes(pePath);
        byte[] expectedIlHash;
        using (var loaded = ModuleDefMD.Load(bytes))
        {
            Dictionary<string, MethodDef>? methodsByFullName = null;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> lenBuf = stackalloc byte[4];

            foreach (var target in metadata.InMemoryIlMethods)
            {
                var match = MethodBodyPeEncryptor.ResolveWrittenMethod(loaded, target, ref methodsByFullName);
                if (match is null || match.RVA == 0 || match.Body is null)
                    throw new InvalidOperationException($"Could not map {target.FullName} for in-memory IL hashing.");

                var rva = (uint)match.RVA;
                var fileOffset = MethodBodyPeEncryptor.RvaToOffset(bytes, rva);
                if (fileOffset < 0 || fileOffset >= bytes.Length)
                    throw new InvalidOperationException($"Could not map RVA 0x{rva:X} for {target.FullName}.");

                if (!MethodBodyPeEncryptor.TryReadMethodBodyLayout(bytes, fileOffset, out var headerSize, out var ilSize))
                    throw new InvalidOperationException($"Could not read method body layout for {target.FullName}.");

                var ilOffset = (long)fileOffset + headerSize;
                if (ilOffset + ilSize > bytes.Length)
                    throw new InvalidOperationException($"Method body for {target.FullName} exceeds the PE image.");

                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, ilSize);
                hasher.AppendData(lenBuf);
                hasher.AppendData(bytes.AsSpan((int)ilOffset, ilSize));
            }

            expectedIlHash = hasher.GetHashAndReset();
        }

        var ilHashOffset = FindUniqueIlHashOffset(bytes, metadata.IlHashMagic);
        Buffer.BlockCopy(expectedIlHash, 0, bytes, ilHashOffset, AntiTamperMetadata.IlHashSize);
        File.WriteAllBytes(pePath, bytes);
    }

    private static int FindUniqueIlHashOffset(byte[] peBytes, byte[] magic)
    {
        var foundOffset = -1;
        var maxStart = peBytes.Length - AntiTamperMetadata.IlBlobSize;
        for (var i = 0; i <= maxStart; i++)
        {
            if (!peBytes.AsSpan(i, magic.Length).SequenceEqual(magic))
                continue;

            if (foundOffset >= 0)
            {
                throw new InvalidOperationException(
                    "Anti-tamper IL hash magic marker appeared more than once; cannot patch expected IL hash unambiguously.");
            }

            foundOffset = i + magic.Length;
        }

        if (foundOffset < 0)
            throw new InvalidOperationException("Anti-tamper IL hash blob was not found; cannot patch expected IL hash.");

        return foundOffset;
    }
}
