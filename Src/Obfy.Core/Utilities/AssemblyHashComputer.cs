using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Obfy.Core.Utilities;

/// <summary>
/// Computes and patches assembly hashes for anti-tamper protection.
/// The integrity hash covers the whole file with the 32-byte hash slot and the
/// strong-name signature blob zeroed, so storing the hash and re-signing after
/// the hash does not change the digest.
/// </summary>
public static class AssemblyHashComputer
{
    /// <summary>
    /// 16-byte marker that precedes the hash slot in the PE image.
    /// Non-ASCII so it is not a searchable "OBFY" fingerprint.
    /// </summary>
    public static readonly byte[] Magic =
    [
        0xA7, 0x3C, 0x91, 0xD4, 0x5E, 0xB2, 0x88, 0xE2,
        0x9C, 0xA8, 0x01, 0xF3, 0x6D, 0x4A, 0xC1, 0x7B
    ];

    public const int HashSize = 32;
    public const int BlobSize = 16 + HashSize;

    /// <summary>
    /// Finds the magic marker and returns the file offset of the 32-byte hash slot.
    /// </summary>
    public static int FindHashOffset(byte[] fileBytes)
    {
        var magic = Magic;
        var max = fileBytes.Length - BlobSize;
        for (var i = 0; i <= max; i++)
        {
            var match = true;
            for (var j = 0; j < magic.Length; j++)
            {
                if (fileBytes[i + j] != magic[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
                return i + magic.Length;
        }

        return -1;
    }

    /// <summary>
    /// SHA-256 of <paramref name="fileBytes"/> with the hash slot and strong-name signature zeroed.
    /// </summary>
    public static byte[] ComputeIntegrityHash(byte[] fileBytes, int hashOffset)
    {
        var copy = (byte[])fileBytes.Clone();
        Array.Clear(copy, hashOffset, HashSize);
        ZeroStrongNameSignature(copy);
        return SHA256.HashData(copy);
    }

    /// <summary>
    /// Locates the magic blob, hashes the file with the hash slot and strong-name
    /// signature blob zeroed, and writes the digest into the slot.
    /// </summary>
    public static void PatchIntegrityHash(string assemblyPath)
    {
        var bytes = File.ReadAllBytes(assemblyPath);
        var hashOffset = FindHashOffset(bytes);
        if (hashOffset < 0)
            throw new InvalidOperationException("Anti-tamper magic blob was not found; cannot patch integrity hash.");

        var hash = ComputeIntegrityHash(bytes, hashOffset);
        Buffer.BlockCopy(hash, 0, bytes, hashOffset, HashSize);
        File.WriteAllBytes(assemblyPath, bytes);
    }

    public static void ZeroStrongNameSignature(byte[] fileBytes)
    {
        if (!TryGetStrongNameSignatureRange(fileBytes, out var offset, out var size))
            return;
        Array.Clear(fileBytes, offset, size);
    }

    public static bool TryGetStrongNameSignatureRange(byte[] pe, out int offset, out int size)
    {
        offset = 0;
        size = 0;
        if (pe.Length < 0x40 || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
            return false;

        var lfanew = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(0x3C));
        if (lfanew < 0x40 || lfanew > (ulong)pe.Length - 26UL)
            return false;
        var peOff = (int)lfanew;
        if (pe[peOff] != (byte)'P' || pe[peOff + 1] != (byte)'E' || pe[peOff + 2] != 0 || pe[peOff + 3] != 0)
            return false;

        var numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 6));
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 20));
        var opt = peOff + 24;
        var sectionStart = (long)opt + sizeOfOptional;
        if (sectionStart > pe.Length)
            return false;

        var magic = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(opt));
        var dd = magic == 0x20B ? opt + 112 : magic == 0x10B ? opt + 96 : -1;
        if (dd < 0 || (dd - opt) + 15 * 8 > sizeOfOptional || dd > pe.Length - 15 * 8)
            return false;

        var numDirs = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd - 4));
        if (numDirs <= 14)
            return false;

        var comRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 14 * 8));
        var comSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 14 * 8 + 4));
        if (comRva == 0 || comSize < 40)
            return false;

        if (!TryRvaToOffset(pe, (int)sectionStart, numberOfSections, comRva, 40u, out var comOff))
            return false;

        var snRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(comOff + 32));
        var snSizeU = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(comOff + 36));
        if (snRva == 0 || snSizeU == 0 || snSizeU > int.MaxValue)
            return false;

        if (!TryRvaToOffset(pe, (int)sectionStart, numberOfSections, snRva, snSizeU, out offset))
            return false;

        if ((long)offset < (long)comOff + 40L && (long)offset + snSizeU > comOff)
            return false;

        size = (int)snSizeU;
        return true;
    }

    private static bool TryRvaToOffset(
        byte[] pe, int sectionStart, int numberOfSections, uint rva, uint dataSize, out int offset)
    {
        offset = 0;
        for (var i = 0; i < numberOfSections; i++)
        {
            var recLong = (long)sectionStart + (long)i * 40;
            if (recLong < 0 || recLong > (long)pe.Length - 40)
                return false;
            var rec = (int)recLong;
            var va = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 12));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 16));
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 20));
            if (rva >= va && (ulong)(rva - va) < rawSize)
            {
                var within = (ulong)(rva - va);
                if (within + dataSize > rawSize)
                    return false;
                var fileOff = (ulong)rawPtr + within;
                if (fileOff + dataSize > (ulong)pe.Length || fileOff > int.MaxValue)
                    return false;
                offset = (int)fileOff;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes SHA-256 of the whole file. Prefer <see cref="ComputeIntegrityHash"/> for anti-tamper.
    /// </summary>
    public static byte[] ComputeAssemblyHash(string assemblyPath)
    {
        return SHA256.HashData(File.ReadAllBytes(assemblyPath));
    }
}
