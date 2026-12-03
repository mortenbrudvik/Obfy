using System;
using System.Buffers.Binary;

namespace Obfy.Runtime;

/// <summary>
/// XOR-decrypts method bodies in a PE image before <c>AssemblyLoadContext.LoadFromStream</c>.
/// A stream load has no mapped module (<c>Marshal.GetHINSTANCE</c> is -1), so the in-assembly
/// decryptor returns without touching the ciphertext and the entry point never runs.
/// This walks the same blob <c>MethodBodyPeEncryptor</c> writes. After a successful pass the
/// method count is set to 0, so a later pass — including one that does see a real module
/// base — does not XOR the plaintext again.
/// </summary>
internal static class MethodImageDecryptor
{
    internal const int MagicLength = 16;
    internal const int HeaderBytes = 8;
    internal const int EntryBytes = 16;
    internal const int KeyOffset = 12;

    private static readonly byte[] MagicBytes = new byte[]
    {
        0xB1, 0x6E, 0x4A, 0xC8, 0x03, 0xF5, 0x9D, 0x2A,
        0x77, 0xE0, 0x14, 0x8C, 0x5B, 0xD3, 0xA6, 0x19
    };

    internal static ReadOnlySpan<byte> Magic => MagicBytes;

    internal static void Decrypt(byte[] pe)
    {
        ArgumentNullException.ThrowIfNull(pe);
        var magicAt = FindMagic(pe);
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

        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(header), 0);
    }

    private static int FindMagic(byte[] pe)
    {
        var magic = Magic;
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
