using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Obfy.Runtime;

/// <summary>
/// Decrypts method bodies in a PE image before <c>AssemblyLoadContext.LoadFromStream</c>.
/// A stream load has no mapped module (<c>Marshal.GetHINSTANCE</c> is -1), so the in-assembly
/// decryptor returns without touching the ciphertext and the entry point never runs.
/// Supports both v2 stream-cipher blobs (encrypted table + per-method nonces) and legacy v1 blobs.
/// After a successful pass the blob header, key, and entries are scrubbed in-memory (count = 0),
/// so a later pass leaves plaintext untouched.
/// </summary>
internal static class MethodImageDecryptor
{
    internal const int MagicLength = 16;
    internal const int HeaderBytes = 8;
    internal const int EntryBytes = 16;
    internal const int KeyOffset = 12;

    internal const int FormatVersion = 2;
    internal const int V2HeaderSize = 56;
    internal const int V2EntrySize = 20;
    internal const int MasterKeySize = 32;
    internal const int CountOffset = 16;
    internal const int FormatVersionOffset = 20;
    internal const int MasterKeyOffset = 24;
    internal const uint TableNonceLo = 0xA5C3F19Du;
    internal const uint TableNonceHi = 0x3D6E7B21u;

    private static readonly byte[] MagicBytes = BuildMagic();

    private static byte[] BuildMagic()
    {
        var encoded = new byte[]
        {
            0x86, 0x24, 0x17, 0xB8, 0x80, 0x63, 0x34, 0x96,
            0xB8, 0x02, 0xE1, 0x84, 0x40, 0xFD, 0xE7, 0x4D
        };
        var magic = new byte[encoded.Length];
        for (var i = 0; i < encoded.Length; i++)
            magic[i] = (byte)(encoded[i] ^ (byte)(0x37 + i * 19));
        return magic;
    }

    internal static ReadOnlySpan<byte> Magic => MagicBytes;

    internal static byte KeyStreamByte(ReadOnlySpan<byte> masterKey, int j, uint nonceLo, uint nonceHi)
    {
        uint s = nonceLo ^ unchecked((uint)(j * 0x9E3779B9u)) ^ unchecked(nonceHi * 0x85EBCA6Bu);
        s ^= s >> 16;
        s = unchecked(s * 0x7FEB352Du);
        s ^= s >> 15;
        return (byte)(masterKey[(j + (int)(nonceLo & 31u)) & 31] ^ (s & 0xFFu) ^ ((s >> 8) & 0xFFu));
    }

    internal static void Decrypt(byte[] pe)
    {
        ArgumentNullException.ThrowIfNull(pe);
        var magic = Magic;
        var magicAt = FindMagic(pe, magic);
        if (magicAt < 0)
            return;

        var header = magicAt + MagicLength;
        if (header + HeaderBytes > pe.Length)
            throw new InvalidOperationException("Method-encryption blob header is truncated.");

        var count = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(header));
        if (count == 0)
            return;
        if (count < 0)
            throw new InvalidOperationException("Method-encryption blob has a negative method count.");

        var formatVersion = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(header + 4));
        if (formatVersion == FormatVersion)
        {
            var legacyKeyMask = new byte[MasterKeySize];
            try
            {
                for (var k = 0; k < MasterKeySize; k++)
                    legacyKeyMask[k] = (byte)(magic[k & 15] ^ ((k * 37 + 0xA5) & 0xFF));
                DecryptV2(pe, magicAt, count, TableNonceLo, TableNonceHi, legacyKeyMask);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(legacyKeyMask);
            }
            return;
        }

        if (formatVersion == 0)
        {
            DecryptV1(pe, header, count);
            return;
        }

        throw new InvalidOperationException($"Unsupported method-encryption blob format version {formatVersion}.");
    }

    internal static void Decrypt(byte[] pe, byte[] magic, uint tableNonceLo, uint tableNonceHi, byte[] keyMask)
    {
        ArgumentNullException.ThrowIfNull(pe);
        ArgumentNullException.ThrowIfNull(magic);
        ArgumentNullException.ThrowIfNull(keyMask);
        if (magic.Length != MagicLength)
            throw new ArgumentException($"Method-encryption magic must be {MagicLength} bytes.", nameof(magic));
        if (keyMask.Length != MasterKeySize)
            throw new ArgumentException($"Method-encryption key mask must be {MasterKeySize} bytes.", nameof(keyMask));

        var magicAt = FindMagic(pe, magic);
        if (magicAt < 0)
            return;

        var header = magicAt + MagicLength;
        if (header + HeaderBytes > pe.Length)
            throw new InvalidOperationException("Method-encryption blob header is truncated.");

        var count = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(header));
        if (count == 0)
            return;
        if (count < 0)
            throw new InvalidOperationException("Method-encryption blob has a negative method count.");

        var formatVersion = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(header + 4));
        if (formatVersion != FormatVersion)
            throw new InvalidOperationException($"Unsupported method-encryption blob format version {formatVersion}.");

        DecryptV2(pe, magicAt, count, tableNonceLo, tableNonceHi, keyMask);
    }

    private static void DecryptV2(
        byte[] pe,
        int magicAt,
        int count,
        uint tableNonceLo,
        uint tableNonceHi,
        ReadOnlySpan<byte> keyMask)
    {
        if (magicAt + V2HeaderSize > pe.Length)
            throw new InvalidOperationException("Method-encryption blob header is truncated.");

        long tableBytesLong = (long)count * V2EntrySize;
        if (magicAt + V2HeaderSize + tableBytesLong > pe.Length || tableBytesLong > int.MaxValue)
            throw new InvalidOperationException("Method-encryption blob is shorter than its method count.");

        var masterKey = new byte[MasterKeySize];
        var table = new byte[(int)tableBytesLong];
        try
        {
            for (var k = 0; k < MasterKeySize; k++)
                masterKey[k] = (byte)(pe[magicAt + MasterKeyOffset + k] ^ keyMask[k]);

            var tableStart = magicAt + V2HeaderSize;
            for (var k = 0; k < table.Length; k++)
                table[k] = (byte)(pe[tableStart + k] ^ KeyStreamByte(masterKey, k, tableNonceLo, tableNonceHi));

            for (var i = 0; i < count; i++)
            {
                var off = i * V2EntrySize;
                var rva = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(off));
                var headerSize = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off + 4));
                var ilSize = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off + 8));
                var nonceLo = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(off + 12));
                var nonceHi = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(off + 16));

                if (rva == 0 || ilSize <= 0 || headerSize <= 0 || (nonceLo == 0 && nonceHi == 0))
                    continue;

                var bodySize = (ulong)headerSize + (ulong)ilSize;
                var fileOffset = RvaToOffset(pe, rva, bodySize);
                if (fileOffset < 0)
                    throw new InvalidOperationException($"Could not map method RVA 0x{rva:X}.");

                var ilOffset = (long)fileOffset + headerSize;
                if (ilOffset < 0 || ilOffset + ilSize > pe.Length)
                    throw new InvalidOperationException($"Method body at RVA 0x{rva:X} exceeds the PE image.");

                var baseOffset = (int)ilOffset;
                for (var b = 0; b < ilSize; b++)
                    pe[baseOffset + b] ^= KeyStreamByte(masterKey, b, nonceLo, nonceHi);
            }

            CryptographicOperations.ZeroMemory(
                pe.AsSpan(magicAt + MagicLength, (V2HeaderSize - MagicLength) + table.Length));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            CryptographicOperations.ZeroMemory(table);
        }
    }

    private static void DecryptV1(byte[] pe, int header, int count)
    {
        var entry = header + HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            if (entry + EntryBytes > pe.Length)
                throw new InvalidOperationException("Method-encryption blob is shorter than its method count.");

            var rva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(entry));
            var headerSize = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(entry + 4));
            var ilSize = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(entry + 8));
            var key = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(entry + KeyOffset));
            entry += EntryBytes;

            if (rva == 0 || ilSize <= 0 || headerSize <= 0 || key == 0)
                continue;

            var bodySize = (ulong)headerSize + (ulong)ilSize;
            var fileOffset = RvaToOffset(pe, rva, bodySize);
            if (fileOffset < 0)
                throw new InvalidOperationException($"Could not map method RVA 0x{rva:X}.");

            var ilOffset = (long)fileOffset + headerSize;
            if (ilOffset < 0 || ilOffset + ilSize > pe.Length)
                throw new InvalidOperationException($"Method body at RVA 0x{rva:X} exceeds the PE image.");

            var keyByte = (byte)key;
            var baseOffset = (int)ilOffset;
            for (var b = 0; b < ilSize; b++)
                pe[baseOffset + b] ^= keyByte;
        }

        CryptographicOperations.ZeroMemory(pe.AsSpan(header, HeaderBytes + count * EntryBytes));
    }

    private static int FindMagic(byte[] pe, ReadOnlySpan<byte> magic)
    {
        var foundAt = -1;
        for (var i = 0; i <= pe.Length - magic.Length; i++)
        {
            if (!pe.AsSpan(i, magic.Length).SequenceEqual(magic))
                continue;

            if (foundAt >= 0)
                throw new InvalidOperationException("Method-encryption blob marker appeared more than once; cannot decrypt methods.");

            foundAt = i;
        }

        return foundAt;
    }

    private static int RvaToOffset(byte[] pe, uint rva, ulong bodySize)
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
            if (rva < virtAddr)
                continue;

            var within = (ulong)(rva - virtAddr);
            if (within < rawSize)
            {
                if (bodySize > rawSize - within)
                    return -1;

                var offset = (ulong)rawPtr + within;
                return offset <= (ulong)pe.Length && bodySize <= (ulong)pe.Length - offset
                    ? (int)offset
                    : -1;
            }
        }

        return -1;
    }
}
