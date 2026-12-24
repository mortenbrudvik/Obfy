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

        PatchIntegrityHash(pePath, context.AntiTamperMetadata);
    }

    private static void PatchIntegrityHash(string pePath, AntiTamperMetadata metadata)
    {
        if (metadata.BlobField is not { } targetField ||
            metadata.Marker is not { Length: AssemblyHashComputer.MagicSize } expectedMarker)
        {
            AssemblyHashComputer.PatchIntegrityHash(pePath);
            return;
        }

        var bytes = File.ReadAllBytes(pePath);
        var hasBridge = metadata.IsIntegrityBridge;
        var expectedBlobSize = hasBridge ? AssemblyHashComputer.BridgeBlobSize : AssemblyHashComputer.BlobSize;

        int blobOffset;
        using (var loaded = ModuleDefMD.Load(bytes))
        {
            var resolvedField = ResolveWrittenField(loaded, targetField);
            if (resolvedField is null || !resolvedField.HasFieldRVA || resolvedField.RVA == 0)
            {
                throw new InvalidOperationException(
                    $"Could not resolve anti-tamper blob field '{targetField.DeclaringType?.FullName}::{targetField.Name}' in written PE.");
            }

            var rva = (uint)resolvedField.RVA;
            blobOffset = MethodBodyPeEncryptor.RvaToOffset(bytes, rva);
            if (blobOffset < 0 || (long)blobOffset + expectedBlobSize > bytes.Length)
            {
                throw new InvalidOperationException(
                    $"Anti-tamper blob RVA 0x{rva:X} maps outside the PE image (offset={blobOffset}, size={expectedBlobSize}).");
            }

            if (resolvedField.InitialValue is { Length: > 0 } initial && initial.Length != expectedBlobSize)
            {
                throw new InvalidOperationException(
                    $"Anti-tamper blob size {initial.Length} does not match expected size {expectedBlobSize}.");
            }

            if (!bytes.AsSpan(blobOffset, AssemblyHashComputer.MagicSize).SequenceEqual(expectedMarker))
            {
                throw new InvalidOperationException(
                    "Anti-tamper blob marker at resolved RVA does not match the expected per-build marker.");
            }
        }

        var hashOffset = blobOffset + AssemblyHashComputer.MagicSize;
        var hash = AssemblyHashComputer.ComputeIntegrityHash(bytes, hashOffset, hasBridge);
        Buffer.BlockCopy(hash, 0, bytes, hashOffset, AssemblyHashComputer.HashSize);
        if (hasBridge)
        {
            for (var i = 0; i < AssemblyHashComputer.BridgeSecretSize; i++)
                bytes[hashOffset + AssemblyHashComputer.HashSize + i] ^= hash[i];
        }

        File.WriteAllBytes(pePath, bytes);
    }

    private static void PatchInMemoryIlHash(string pePath, AntiTamperMetadata metadata)
    {
        var bytes = File.ReadAllBytes(pePath);
        var hasBridge = metadata.IsIntegrityBridge;
        var expectedIlBlobSize = hasBridge ? AntiTamperMetadata.IlBridgeBlobSize : AntiTamperMetadata.IlBlobSize;
        byte[] expectedIlHash;
        var ilHashOffset = -1;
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

            if (metadata.IlBlobField is { } targetIlField)
            {
                var resolvedIlField = ResolveWrittenField(loaded, targetIlField);
                if (resolvedIlField is null || !resolvedIlField.HasFieldRVA || resolvedIlField.RVA == 0)
                    throw new InvalidOperationException($"Could not resolve anti-tamper IL blob field '{targetIlField.FullName}'.");

                var ilBlobOffset = MethodBodyPeEncryptor.RvaToOffset(bytes, (uint)resolvedIlField.RVA);
                if (ilBlobOffset < 0 || (long)ilBlobOffset + expectedIlBlobSize > bytes.Length)
                    throw new InvalidOperationException("Anti-tamper IL blob RVA maps outside the PE image.");

                if (!bytes.AsSpan(ilBlobOffset, AntiTamperMetadata.IlMagicSize).SequenceEqual(metadata.IlHashMagic))
                    throw new InvalidOperationException("Anti-tamper IL blob marker at resolved RVA does not match expected marker.");

                ilHashOffset = ilBlobOffset + AntiTamperMetadata.IlMagicSize;
            }
        }

        if (ilHashOffset < 0)
            ilHashOffset = FindUniqueIlHashOffset(bytes, metadata.IlHashMagic, expectedIlBlobSize);

        Buffer.BlockCopy(expectedIlHash, 0, bytes, ilHashOffset, AntiTamperMetadata.IlHashSize);
        if (hasBridge)
        {
            for (var i = 0; i < AntiTamperMetadata.IlHashSize; i++)
                bytes[ilHashOffset + AntiTamperMetadata.IlHashSize + i] ^= expectedIlHash[i];
        }
        File.WriteAllBytes(pePath, bytes);
    }

    private static FieldDef? ResolveWrittenField(ModuleDefMD loaded, FieldDef target)
    {
        var targetDeclaringType = target.DeclaringType?.FullName;
        var targetName = target.Name.String;
        if (string.IsNullOrEmpty(targetDeclaringType) || string.IsNullOrEmpty(targetName))
            return null;

        foreach (var type in loaded.GetTypes())
        {
            if (!string.Equals(type.FullName, targetDeclaringType, StringComparison.Ordinal))
                continue;

            foreach (var field in type.Fields)
            {
                if (string.Equals(field.Name.String, targetName, StringComparison.Ordinal))
                    return field;
            }
        }

        return null;
    }

    private static int FindUniqueIlHashOffset(byte[] peBytes, byte[] magic, int expectedIlBlobSize)
    {
        var foundOffset = -1;
        var maxStart = peBytes.Length - expectedIlBlobSize;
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
