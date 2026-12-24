using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Encrypts method IL in a written PE using a v2 ARX stream cipher (or legacy v1 single-byte XOR)
/// and patches the runtime decryptor blob with encrypted RVAs/sizes/nonces.
/// </summary>
internal static class MethodBodyPeEncryptor
{
    public static void Encrypt(string assemblyPath, MethodEncryptionMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var bytes = File.ReadAllBytes(assemblyPath);
        using var loaded = ModuleDefMD.Load(bytes);

        var masterKey = metadata.MasterKey;
        var isJitHook = metadata.IsJitHook;
        var isV2 = masterKey is { Length: MethodEncryptionMetadata.MasterKeySize };
        if (isJitHook && !isV2)
            throw new InvalidOperationException("JIT-hook method encryption requires a 32-byte master key.");

        if (isJitHook)
            metadata.JitEntries.Clear();

        Dictionary<string, MethodDef>? methodsByFullName = null;
        var encryptedOffsets = new HashSet<int>();
        var v2Entries = isV2 && !isJitHook
            ? new List<(uint Rva, int HeaderSize, int IlSize, uint NonceLo, uint NonceHi)>(metadata.Entries.Count)
            : null;
        var v1Entries = isV2
            ? null
            : new List<(uint Rva, int HeaderSize, int IlSize, byte Key)>(metadata.Entries.Count);

        foreach (var item in metadata.Entries)
        {
            var match = ResolveWrittenMethod(loaded, item.Method, ref methodsByFullName);
            if (match is null || match.RVA == 0 || match.Body is null)
                throw new InvalidOperationException($"Could not map {item.Method.FullName} for IL encryption.");

            var rva = (uint)match.RVA;
            var fileOffset = RvaToOffset(bytes, rva);
            if (fileOffset < 0 || fileOffset >= bytes.Length)
                throw new InvalidOperationException($"Could not map RVA 0x{rva:X} for {item.Method.FullName}.");

            if (!TryReadMethodBodyLayout(bytes, fileOffset, out var headerSize, out var ilSize))
                throw new InvalidOperationException($"Could not read method body layout for {item.Method.FullName}.");

            var ilOffset = (long)fileOffset + headerSize;
            if (ilOffset + ilSize > bytes.Length)
                throw new InvalidOperationException($"Method body for {item.Method.FullName} exceeds the PE image.");

            if (isV2)
            {
                var baseOffset = (int)ilOffset;
                if (!encryptedOffsets.Add(baseOffset))
                {
                    throw new InvalidOperationException(
                        $"Method {item.Method.FullName} shares PE body offset 0x{baseOffset:X} with another encrypted method; disable ShareMethodBodies when writing the PE.");
                }
                for (var j = 0; j < ilSize; j++)
                    bytes[baseOffset + j] ^= KeyStreamByte(masterKey!, j, item.NonceLo, item.NonceHi);

                if (isJitHook)
                {
                    var cipherHash = SHA256.HashData(bytes.AsSpan(baseOffset, ilSize));
                    metadata.JitEntries.Add(new JitHookMethodRecord((uint)ilSize, cipherHash, item.NonceLo, item.NonceHi));
                }
                else
                {
                    v2Entries!.Add((rva, headerSize, ilSize, item.NonceLo, item.NonceHi));
                }
            }
            else
            {
                var baseOffset = (int)ilOffset;
                if (!encryptedOffsets.Add(baseOffset))
                {
                    throw new InvalidOperationException(
                        $"Method {item.Method.FullName} shares PE body offset 0x{baseOffset:X} with another encrypted method; disable ShareMethodBodies when writing the PE.");
                }
                for (var i = 0; i < ilSize; i++)
                    bytes[baseOffset + i] ^= item.Key;

                v1Entries!.Add((rva, headerSize, ilSize, item.Key));
            }
        }

        var count = isJitHook ? metadata.JitEntries.Count : (isV2 ? v2Entries!.Count : v1Entries!.Count);
        if (count != metadata.Entries.Count)
            throw new InvalidOperationException("Method-encryption PE rewrite dropped one or more methods.");

        if (!isJitHook)
        {
            var buildParams = metadata.BuildParams;
            var magic = buildParams is not null ? buildParams.Magic : MethodEncryptionMetadata.Magic;
            if (isV2)
            {
                var tableNonceLo = buildParams?.TableNonceLo ?? MethodEncryptionMetadata.TableNonceLo;
                var tableNonceHi = buildParams?.TableNonceHi ?? MethodEncryptionMetadata.TableNonceHi;
                PatchBlobV2(bytes, magic, v2Entries!, masterKey!, tableNonceLo, tableNonceHi);
            }
            else
            {
                PatchBlobV1(bytes, magic, v1Entries!);
            }
        }

        File.WriteAllBytes(assemblyPath, bytes);
    }

    internal static byte KeyStreamByte(ReadOnlySpan<byte> masterKey, int j, uint nonceLo, uint nonceHi)
    {
        uint s = nonceLo ^ unchecked((uint)(j * 0x9E3779B9u)) ^ unchecked(nonceHi * 0x85EBCA6Bu);
        s ^= s >> 16;
        s = unchecked(s * 0x7FEB352Du);
        s ^= s >> 15;
        return (byte)(masterKey[(j + (int)(nonceLo & 31u)) & 31] ^ (s & 0xFFu) ^ ((s >> 8) & 0xFFu));
    }

    internal static MethodDef? ResolveWrittenMethod(
        ModuleDefMD loaded,
        MethodDef target,
        ref Dictionary<string, MethodDef>? methodsByFullName)
    {
        if (target.Rid != 0)
        {
            var resolved = loaded.ResolveMethod(target.Rid);
            if (resolved is not null &&
                resolved.MDToken.Raw == target.MDToken.Raw &&
                string.Equals(resolved.FullName, target.FullName, StringComparison.Ordinal))
            {
                return resolved;
            }
        }

        methodsByFullName ??= IndexMethods(loaded);
        methodsByFullName.TryGetValue(target.FullName, out var match);
        return match;
    }

    // Fallback for in-memory MethodDefUser methods (Rid == 0) or methods whose RID shifted after metadata pruning.
    private static Dictionary<string, MethodDef> IndexMethods(ModuleDef module)
    {
        var index = new Dictionary<string, MethodDef>(StringComparer.Ordinal);
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
                index.TryAdd(method.FullName, method);
        }

        return index;
    }

    internal static bool TryReadMethodBodyLayout(byte[] pe, int fileOffset, out int headerSize, out int ilSize)
    {
        headerSize = 0;
        ilSize = 0;
        if (fileOffset < 0 || fileOffset >= pe.Length)
            return false;

        var first = pe[fileOffset];
        switch (first & 3)
        {
            case 2: // Tiny
                headerSize = 1;
                ilSize = first >> 2;
                break;
            case 3: // Fat
                if ((long)fileOffset + 12 > pe.Length)
                    return false;
                headerSize = ((pe[fileOffset + 1] >> 4) & 0xF) * 4;
                if (headerSize < 12 || (long)fileOffset + headerSize > pe.Length)
                    return false;
                ilSize = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(fileOffset + 4));
                break;
            default:
                return false;
        }

        return ilSize > 0 && (long)fileOffset + headerSize + ilSize <= pe.Length;
    }

    internal static int RvaToOffset(byte[] pe, uint rva)
    {
        if (pe.Length < 0x40)
            return -1;
        var eLfanew = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(0x3C));
        if (eLfanew < 0 || (long)eLfanew + 24 > pe.Length)
            return -1;

        var peOff = eLfanew;
        var numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 6));
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 20));
        var sectionStart = (long)peOff + 24 + sizeOfOptional;
        if (sectionStart < 0 || sectionStart > pe.Length)
            return -1;
        const int sectionSize = 40;

        for (var i = 0; i < numberOfSections; i++)
        {
            var sLong = sectionStart + (long)i * sectionSize;
            if (sLong + sectionSize > pe.Length)
                break;
            var s = (int)sLong;
            var virtAddr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(s + 12));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(s + 16));
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(s + 20));
            if (rva >= virtAddr && (ulong)(rva - virtAddr) < rawSize)
            {
                var offset = (ulong)rawPtr + (ulong)(rva - virtAddr);
                return offset < (ulong)pe.Length ? (int)offset : -1;
            }
        }

        return -1;
    }

    private static int FindUniqueBlobMarker(byte[] pe, ReadOnlySpan<byte> magic)
    {
        var foundAt = -1;
        for (var i = 0; i <= pe.Length - magic.Length; i++)
        {
            if (!pe.AsSpan(i, magic.Length).SequenceEqual(magic))
                continue;

            if (foundAt >= 0)
                throw new InvalidOperationException("Method-encryption blob marker appeared more than once; cannot patch RVAs.");

            foundAt = i;
        }

        if (foundAt < 0)
            throw new InvalidOperationException("Method-encryption blob was not found; cannot patch RVAs.");

        return foundAt;
    }

    private static void PatchBlobV1(byte[] pe, ReadOnlySpan<byte> magic, List<(uint Rva, int HeaderSize, int IlSize, byte Key)> entries)
    {
        var foundAt = FindUniqueBlobMarker(pe, magic);
        var headerOffset = (long)foundAt + MethodEncryptionMetadata.MagicLength;
        var requiredBytes = MethodEncryptionMetadata.HeaderBytes + (long)entries.Count * MethodEncryptionMetadata.EntryBytes;
        if (headerOffset + requiredBytes > pe.Length)
            throw new InvalidOperationException("Method-encryption blob is too small to store every entry.");

        var offset = (int)headerOffset;
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(offset), entries.Count);
        offset += MethodEncryptionMetadata.HeaderBytes;
        foreach (var (rva, header, size, key) in entries)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(offset), rva);
            BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(offset + 4), header);
            BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(offset + 8), size);
            BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(offset + MethodEncryptionMetadata.KeyOffset), key);
            offset += MethodEncryptionMetadata.EntryBytes;
        }
    }

    private static void PatchBlobV2(
        byte[] pe,
        ReadOnlySpan<byte> magic,
        List<(uint Rva, int HeaderSize, int IlSize, uint NonceLo, uint NonceHi)> entries,
        byte[] masterKey,
        uint tableNonceLo,
        uint tableNonceHi)
    {
        var foundAt = FindUniqueBlobMarker(pe, magic);
        var requiredBytes = MethodEncryptionMetadata.V2HeaderSize + (long)entries.Count * MethodEncryptionMetadata.V2EntrySize;
        if (foundAt + requiredBytes > pe.Length)
            throw new InvalidOperationException("Method-encryption blob is too small to store every entry.");

        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(foundAt + MethodEncryptionMetadata.CountOffset), entries.Count);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(foundAt + MethodEncryptionMetadata.FormatVersionOffset), MethodEncryptionMetadata.FormatVersion);

        var table = new byte[entries.Count * MethodEncryptionMetadata.V2EntrySize];
        try
        {
            var offset = 0;
            foreach (var (rva, header, size, nonceLo, nonceHi) in entries)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(offset), rva);
                BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(offset + 4), header);
                BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(offset + 8), size);
                BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(offset + 12), nonceLo);
                BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(offset + 16), nonceHi);
                offset += MethodEncryptionMetadata.V2EntrySize;
            }

            for (var j = 0; j < table.Length; j++)
            {
                table[j] ^= KeyStreamByte(
                    masterKey,
                    j,
                    tableNonceLo,
                    tableNonceHi);
            }

            table.AsSpan().CopyTo(pe.AsSpan(foundAt + MethodEncryptionMetadata.V2HeaderSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(table);
        }
    }
}
