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
    /// Built at runtime from XOR-encoded bytes so Obfy.Core.dll itself does not
    /// contain the literal 16-byte marker sequence, and non-ASCII so it is not
    /// a searchable "OBFY" fingerprint.
    /// </summary>
    public static readonly byte[] Magic = BuildMagic();

    public const int HashSize = 32;
    public const int BlobSize = 16 + HashSize;

    private static byte[] BuildMagic()
    {
        const byte mask = 0x5A;
        ReadOnlySpan<byte> encoded =
        [
            unchecked((byte)(0xA7 ^ (byte)(mask + 0 * 17))),
            unchecked((byte)(0x3C ^ (byte)(mask + 1 * 17))),
            unchecked((byte)(0x91 ^ (byte)(mask + 2 * 17))),
            unchecked((byte)(0xD4 ^ (byte)(mask + 3 * 17))),
            unchecked((byte)(0x5E ^ (byte)(mask + 4 * 17))),
            unchecked((byte)(0xB2 ^ (byte)(mask + 5 * 17))),
            unchecked((byte)(0x88 ^ (byte)(mask + 6 * 17))),
            unchecked((byte)(0xE2 ^ (byte)(mask + 7 * 17))),
            unchecked((byte)(0x9C ^ (byte)(mask + 8 * 17))),
            unchecked((byte)(0xA8 ^ (byte)(mask + 9 * 17))),
            unchecked((byte)(0x01 ^ (byte)(mask + 10 * 17))),
            unchecked((byte)(0xF3 ^ (byte)(mask + 11 * 17))),
            unchecked((byte)(0x6D ^ (byte)(mask + 12 * 17))),
            unchecked((byte)(0x4A ^ (byte)(mask + 13 * 17))),
            unchecked((byte)(0xC1 ^ (byte)(mask + 14 * 17))),
            unchecked((byte)(0x7B ^ (byte)(mask + 15 * 17)))
        ];

        var magic = new byte[encoded.Length];
        for (var i = 0; i < encoded.Length; i++)
            magic[i] = (byte)(encoded[i] ^ (byte)(mask + i * 17));
        return magic;
    }

    /// <summary>
    /// Finds the unique magic marker and returns the file offset of the 32-byte hash slot.
    /// Throws <see cref="InvalidOperationException"/> if the marker occurs more than once.
    /// </summary>
    public static int FindHashOffset(byte[] fileBytes)
    {
        ArgumentNullException.ThrowIfNull(fileBytes);
        var magic = Magic;
        var max = fileBytes.Length - BlobSize;
        var foundOffset = -1;
        for (var i = 0; i <= max; i++)
        {
            if (!fileBytes.AsSpan(i, magic.Length).SequenceEqual(magic))
                continue;

            if (foundOffset >= 0)
            {
                throw new InvalidOperationException(
                    "Anti-tamper magic marker appeared more than once; cannot locate integrity hash unambiguously.");
            }

            foundOffset = i + magic.Length;
        }

        return foundOffset;
    }

    /// <summary>
    /// SHA-256 of <paramref name="fileBytes"/> with the hash slot, strong-name signature,
    /// PE CheckSum, Authenticode DataDirectory[4], and any trailing Authenticode signature excluded.
    /// </summary>
    public static byte[] ComputeIntegrityHash(byte[] fileBytes, int hashOffset)
    {
        var copy = (byte[])fileBytes.Clone();
        Array.Clear(copy, hashOffset, HashSize);
        ZeroStrongNameSignature(copy);
        var hashLength = ZeroAuthenticodeAndCheckSum(copy, hashOffset);
        return SHA256.HashData(copy.AsSpan(0, hashLength));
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

    /// <summary>
    /// Zeroes PE OptionalHeader <c>CheckSum</c> and <c>DataDirectory[4]</c> (Security/Certificate Table)
    /// in <paramref name="pe"/>, and returns the byte length to hash (excluding a valid appended
    /// Authenticode trailer at EOF, or <c>pe.Length</c> when none is present).
    /// </summary>
    public static int ZeroAuthenticodeAndCheckSum(byte[] pe, int hashOffset = -1)
    {
        ArgumentNullException.ThrowIfNull(pe);
        if (!TryReadPeHeader(pe, out var numberOfSections, out var sizeOfOptional, out var opt, out var sectionStart, out var dd, out var numDirs))
            return pe.Length;

        if (sizeOfOptional >= 68 && (long)opt + 68 <= pe.Length)
            Array.Clear(pe, opt + 64, 4);

        if (dd < 0 || (dd - opt) + 5 * 8 > sizeOfOptional || (long)dd + 40 > pe.Length || numDirs <= 4)
            return pe.Length;

        var certOffset = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 32));
        var certSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 36));
        Array.Clear(pe, dd + 32, 8);

        if (certOffset > 0 && certSize > 0 && (ulong)certOffset + certSize == (ulong)pe.Length)
        {
            if (!TryComputePeImageEndOffset(pe, (int)sectionStart, numberOfSections, out var minCertOffset))
                return pe.Length;

            if (certOffset >= minCertOffset &&
                (hashOffset < 0 || certOffset >= (long)hashOffset + HashSize) &&
                certOffset <= int.MaxValue)
            {
                return (int)certOffset;
            }
        }

        return pe.Length;
    }

    public static bool TryGetStrongNameSignatureRange(byte[] pe, out int offset, out int size)
    {
        offset = 0;
        size = 0;
        if (!TryReadPeHeader(pe, out var numberOfSections, out var sizeOfOptional, out var opt, out var sectionStart, out var dd, out var numDirs))
            return false;

        if (dd < 0 || (dd - opt) + 15 * 8 > sizeOfOptional || dd > pe.Length - 15 * 8 || numDirs <= 14)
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

    private static bool TryReadPeHeader(
        byte[] pe,
        out int numberOfSections,
        out int sizeOfOptional,
        out int opt,
        out long sectionStart,
        out int dd,
        out uint numDirs)
    {
        numberOfSections = 0;
        sizeOfOptional = 0;
        opt = 0;
        sectionStart = 0;
        dd = -1;
        numDirs = 0;

        if (pe.Length < 0x40 || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
            return false;

        var lfanew = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(0x3C));
        if (lfanew < 0x40 || lfanew > (ulong)pe.Length - 26UL)
            return false;
        var peOff = (int)lfanew;
        if (pe[peOff] != (byte)'P' || pe[peOff + 1] != (byte)'E' || pe[peOff + 2] != 0 || pe[peOff + 3] != 0)
            return false;

        numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 6));
        sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 20));
        opt = peOff + 24;
        sectionStart = (long)opt + sizeOfOptional;
        if (sectionStart > pe.Length || sizeOfOptional < 2 || (long)opt + 2 > pe.Length)
            return false;

        var magic = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(opt));
        dd = magic == 0x20B ? opt + 112 : magic == 0x10B ? opt + 96 : -1;
        if (dd >= 0 && (dd - opt) <= sizeOfOptional && dd <= pe.Length)
            numDirs = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd - 4));

        return true;
    }

    private static bool TryComputePeImageEndOffset(byte[] pe, int sectionStart, int numberOfSections, out long minEndOffset)
    {
        minEndOffset = (long)sectionStart + (long)numberOfSections * 40L;
        for (var i = 0; i < numberOfSections; i++)
        {
            var recLong = (long)sectionStart + (long)i * 40L;
            if (recLong < 0 || recLong > (long)pe.Length - 40)
                return false;
            var rec = (int)recLong;
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 16));
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 20));
            if (rawSize > 0)
            {
                var end = (long)rawPtr + rawSize;
                if (end > minEndOffset)
                    minEndOffset = end;
            }
        }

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
