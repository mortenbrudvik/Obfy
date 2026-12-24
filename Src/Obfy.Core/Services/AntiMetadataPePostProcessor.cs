using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Opt-in post-write PE and CLI metadata anti-analysis hardening processor.
/// Runs after <see cref="MethodEncryptionPePostProcessor"/> (Order 10) and before
/// <see cref="AntiTamperPePostProcessor"/> (Order 20) and strong-name signing so that
/// anti-tamper integrity hashes and strong-name signatures cover the hardened PE.
/// </summary>
public sealed class AntiMetadataPePostProcessor : IPePostProcessor
{
    private const int DosHeaderEnd = 0x40;
    private const int DosElfanewOffset = 0x3C;
    private const int SectionHeaderSize = 40;
    private const uint CliMetadataMagic = 0x424A5342u; // "BSJB"
    private const string SectionAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_$";

    private static readonly HashSet<string> StandardSectionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".text", ".reloc", ".sdata", ".rdata", ".data", ".bss", ".rsrc", ".idata", ".edata", ".tls", ".pdata", ".xdata"
    };

    public int Order => 15;

    public void Process(string pePath, PipelineContext context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pePath);
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Settings.Protection.AntiMetadataAnalysis ||
            context.WebcilMetadata is not null ||
            !RuntimeProfileGating.AllowsPeMutation(context.Settings.RuntimeProfile))
        {
            return;
        }

        var pe = File.ReadAllBytes(pePath);
        if (!TryValidatePe(pe, out var peOff, out var numberOfSections, out var sizeOfOptional, out var opt, out var sectionStart))
            return;

        ScrubDosStub(pe, peOff);
        ScrubCoffAndLinkerFingerprints(pe, peOff, opt, sizeOfOptional);
        ScrubDebugDirectory(pe, opt, sizeOfOptional, sectionStart, numberOfSections);
        RandomizeSectionNames(pe, sectionStart, numberOfSections);
        ScrubMetadataVersionPadding(pe, opt, sizeOfOptional, sectionStart, numberOfSections);

        File.WriteAllBytes(pePath, pe);
        context.Statistics.ProtectionsApplied++;
    }

    private static bool TryValidatePe(
        byte[] pe,
        out int peOff,
        out int numberOfSections,
        out int sizeOfOptional,
        out int opt,
        out long sectionStart)
    {
        peOff = 0;
        numberOfSections = 0;
        sizeOfOptional = 0;
        opt = 0;
        sectionStart = 0;

        if (pe.Length < DosHeaderEnd || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
            return false;

        var eLfanew = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(DosElfanewOffset));
        if (eLfanew < DosHeaderEnd || eLfanew > (ulong)pe.Length - 24UL)
            return false;

        peOff = (int)eLfanew;
        if (pe[peOff] != (byte)'P' || pe[peOff + 1] != (byte)'E' || pe[peOff + 2] != 0 || pe[peOff + 3] != 0)
            return false;

        numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 6));
        sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(peOff + 20));
        opt = peOff + 24;
        sectionStart = (long)opt + sizeOfOptional;
        return sizeOfOptional >= 4 && sectionStart <= pe.Length;
    }

    private static void ScrubDosStub(byte[] pe, int peOff)
    {
        if (peOff <= DosHeaderEnd)
            return;

        var stub = pe.AsSpan(DosHeaderEnd, peOff - DosHeaderEnd);
        do
        {
            RandomNumberGenerator.Fill(stub);
        }
        while (ContainsAsciiCaseInsensitive(stub, "DOS"u8) || ContainsAsciiCaseInsensitive(stub, "mode"u8));
    }

    private static bool ContainsAsciiCaseInsensitive(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
            return false;

        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < needle.Length; j++)
            {
                var a = haystack[i + j];
                var b = needle[j];
                if (a >= (byte)'A' && a <= (byte)'Z')
                    a = (byte)(a + 32);
                if (b >= (byte)'A' && b <= (byte)'Z')
                    b = (byte)(b + 32);
                if (a != b)
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
                return true;
        }

        return false;
    }

    private static void ScrubDebugDirectory(
        byte[] pe,
        int opt,
        int sizeOfOptional,
        long sectionStart,
        int numberOfSections)
    {
        if (sizeOfOptional < 2 || (long)opt + 2 > pe.Length)
            return;

        var magic = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(opt));
        var dd = magic == 0x20B ? opt + 112 : magic == 0x10B ? opt + 96 : -1;
        if (dd < 0 || (dd - opt) + 7 * 8 > sizeOfOptional || (long)dd + 7 * 8 > pe.Length)
            return;

        var numDirs = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd - 4));
        if (numDirs <= 6)
            return;

        var dbgRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 6 * 8));
        var dbgSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 6 * 8 + 4));
        if (dbgRva == 0 || dbgSize == 0)
            return;

        if (TryRvaToOffset(pe, sectionStart, numberOfSections, dbgRva, dbgSize, out var dbgOff))
        {
            var peHeaderEnd = (ulong)(sectionStart + (long)numberOfSections * SectionHeaderSize);
            var payloadRanges = new List<(int Offset, int Size)>();
            var entryCount = dbgSize / 28;
            for (uint i = 0; i < entryCount; i++)
            {
                var entryOff = dbgOff + (int)(i * 28);
                var sizeOfData = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(entryOff + 16, 4));
                var pointerToRawData = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(entryOff + 24, 4));
                if (sizeOfData > 0 && (ulong)pointerToRawData >= peHeaderEnd && (ulong)pointerToRawData + sizeOfData <= (ulong)pe.Length)
                    payloadRanges.Add(((int)pointerToRawData, (int)sizeOfData));
            }

            foreach (var range in payloadRanges)
                Array.Clear(pe, range.Offset, range.Size);

            Array.Clear(pe, dbgOff, (int)dbgSize);
        }

        Array.Clear(pe, dd + 6 * 8, 8);
    }

    private static void ScrubCoffAndLinkerFingerprints(byte[] pe, int peOff, int opt, int sizeOfOptional)
    {
        // Zero COFF TimeDateStamp (peOff + 8), PointerToSymbolTable (peOff + 12), NumberOfSymbols (peOff + 16).
        Array.Clear(pe, peOff + 8, 12);

        if (sizeOfOptional >= 4 && (long)opt + 4 <= pe.Length)
        {
            pe[opt + 2] = 0; // MajorLinkerVersion
            pe[opt + 3] = 0; // MinorLinkerVersion
        }
    }

    private static void RandomizeSectionNames(byte[] pe, long sectionStart, int numberOfSections)
    {
        var usedNames = new HashSet<string>(StandardSectionNames, StringComparer.Ordinal);
        Span<byte> nameBuffer = stackalloc byte[8];

        for (var i = 0; i < numberOfSections; i++)
        {
            var recLong = sectionStart + (long)i * SectionHeaderSize;
            if (recLong < 0 || recLong + SectionHeaderSize > pe.Length)
                break;

            var rec = (int)recLong;
            var currentName = ReadSectionName(pe.AsSpan(rec, 8));
            if (string.Equals(currentName, ".rsrc", StringComparison.OrdinalIgnoreCase))
                continue;

            var generated = GenerateUniqueSectionName(usedNames);
            Encoding.ASCII.GetBytes(generated, nameBuffer);
            nameBuffer.CopyTo(pe.AsSpan(rec, 8));
        }
    }

    private static string ReadSectionName(ReadOnlySpan<byte> raw)
    {
        var nul = raw.IndexOf((byte)0);
        var slice = nul >= 0 ? raw[..nul] : raw;
        return Encoding.ASCII.GetString(slice);
    }

    private static string GenerateUniqueSectionName(HashSet<string> usedNames)
    {
        Span<char> chars = stackalloc char[8];
        while (true)
        {
            chars[0] = '.';
            for (var i = 1; i < chars.Length; i++)
                chars[i] = SectionAlphabet[RandomNumberGenerator.GetInt32(SectionAlphabet.Length)];

            var candidate = new string(chars);
            if (usedNames.Add(candidate))
                return candidate;
        }
    }

    private static void ScrubMetadataVersionPadding(
        byte[] pe,
        int opt,
        int sizeOfOptional,
        long sectionStart,
        int numberOfSections)
    {
        if (sizeOfOptional < 2 || (long)opt + 2 > pe.Length)
            return;

        var magic = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(opt));
        var dd = magic == 0x20B ? opt + 112 : magic == 0x10B ? opt + 96 : -1;
        if (dd < 0 || (dd - opt) + 15 * 8 > sizeOfOptional || (long)dd + 15 * 8 > pe.Length)
            return;

        var numDirs = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd - 4));
        if (numDirs <= 14)
            return;

        var comRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 14 * 8));
        var comSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(dd + 14 * 8 + 4));
        if (comRva == 0 || comSize < 16)
            return;

        if (!TryRvaToOffset(pe, sectionStart, numberOfSections, comRva, 16u, out var comOff))
            return;

        var mdRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(comOff + 8));
        var mdSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(comOff + 12));
        if (mdRva == 0 || mdSize < 20)
            return;

        if (!TryRvaToOffset(pe, sectionStart, numberOfSections, mdRva, 20u, out var mdOff))
            return;

        if (BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(mdOff)) != CliMetadataMagic)
            return;

        var versionLen = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(mdOff + 12));
        if (versionLen == 0 || versionLen > mdSize - 16 || (long)mdOff + 16L + versionLen > pe.Length)
            return;

        var versionSpan = pe.AsSpan(mdOff + 16, (int)versionLen);
        var nulIndex = versionSpan.IndexOf((byte)0);
        if (nulIndex < 0)
            return;

        for (var k = nulIndex + 1; k < versionSpan.Length; k++)
            versionSpan[k] = (byte)RandomNumberGenerator.GetInt32(1, 256);
    }

    private static bool TryRvaToOffset(
        byte[] pe,
        long sectionStart,
        int numberOfSections,
        uint rva,
        uint dataSize,
        out int offset)
    {
        offset = 0;
        for (var i = 0; i < numberOfSections; i++)
        {
            var recLong = sectionStart + (long)i * SectionHeaderSize;
            if (recLong < 0 || recLong + SectionHeaderSize > pe.Length)
                return false;

            var rec = (int)recLong;
            var va = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 12));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 16));
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(rec + 20));
            if (rva < va || (ulong)(rva - va) >= rawSize)
                continue;

            var within = (ulong)(rva - va);
            if (within + dataSize > rawSize)
                return false;

            var fileOff = (ulong)rawPtr + within;
            if (fileOff + dataSize > (ulong)pe.Length || fileOff > int.MaxValue)
                return false;

            offset = (int)fileOff;
            return true;
        }

        return false;
    }
}
