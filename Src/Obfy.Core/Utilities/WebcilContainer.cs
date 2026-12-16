using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Obfy.Core.Utilities;

/// <summary>
/// Captured container metadata for a WebAssembly-wrapped .NET Webcil (<c>.wasm</c>) assembly,
/// enabling lossless re-wrapping after obfuscation.
/// </summary>
public sealed class WebcilMetadata
{
    /// <summary>Webcil format major version (0 for .NET 8/9/10 IL-only; 1 for table-base variant).</summary>
    public ushort VersionMajor { get; init; }

    /// <summary>Webcil format minor version.</summary>
    public ushort VersionMinor { get; init; }

    /// <summary>Reserved header field (relocation section index or 0).</summary>
    public ushort Reserved0 { get; init; }

    /// <summary>Webcil v1 table base offset (0 for v0).</summary>
    public uint TableBase { get; init; }

    /// <summary>Whether the source WASM stored the Webcil payload in an active Data segment (vs passive segments).</summary>
    public bool IsActiveDataSegment { get; init; }

    /// <summary>Linear memory byte offset of an active Webcil Data segment (0 for passive segments).</summary>
    public uint DataOffset { get; init; }

    /// <summary>Initial linear memory page count from the WASM Memory/Import section.</summary>
    public uint InitialMemoryPages { get; init; }

    /// <summary>Optional maximum linear memory page count from the WASM Memory/Import section.</summary>
    public uint? MaxMemoryPages { get; init; }

    internal IReadOnlyList<WasmSection>? OriginalSections { get; init; }
}

internal readonly record struct WasmSection(byte Id, byte[] Payload);

/// <summary>
/// Pure-C# .NET 8/9/10 Webcil v0 and v1 container unwrap/rewrap utility (<c>WbIL</c> inside WebAssembly <c>.wasm</c>).
/// Supports both standard .NET SDK passive-segment Webcil wrappers and active-segment WASM containers.
/// </summary>
public static class WebcilContainer
{
    private const int WebcilV0HeaderSize = 28;
    private const int WebcilV1HeaderSize = 32;
    private const int WebcilSectionHeaderSize = 16;
    private const int PeDosStubSize = 0x80;
    private const int PeCoffHeaderSize = 20;
    private const int Pe32OptionalHeaderSize = 0xE0;
    private const int PeSectionHeaderSize = 40;
    private const int PeDebugEntrySize = 28;
    private const uint PeFileAlignment = 0x200;
    private const int WasmPageSize = 65536;

    private static ReadOnlySpan<byte> WasmMagicAndVersion => [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00];
    private static ReadOnlySpan<byte> WebcilMagic => [(byte)'W', (byte)'b', (byte)'I', (byte)'L'];

    private const byte SectionCustom = 0;
    private const byte SectionType = 1;
    private const byte SectionImport = 2;
    private const byte SectionFunction = 3;
    private const byte SectionMemory = 5;
    private const byte SectionGlobal = 6;
    private const byte SectionExport = 7;
    private const byte SectionCode = 10;
    private const byte SectionData = 11;
    private const byte SectionDataCount = 12;

    // Official Microsoft.NET.WebAssembly.Webcil template sections (Type, Import, Function, Export, DataCount, Code, Custom name).
    private static readonly byte[] DefaultTypePayload = [0x02, 0x60, 0x01, 0x7F, 0x00, 0x60, 0x02, 0x7F, 0x7F, 0x00];
    private static readonly byte[] DefaultImportPayload =
    [
        0x01,
        0x06, (byte)'w', (byte)'e', (byte)'b', (byte)'c', (byte)'i', (byte)'l',
        0x06, (byte)'m', (byte)'e', (byte)'m', (byte)'o', (byte)'r', (byte)'y',
        0x02, 0x00, 0x01
    ];
    private static readonly byte[] DefaultFunctionPayload = [0x02, 0x00, 0x01];
    private static readonly byte[] DefaultExportPayload =
    [
        0x04,
        0x0D, (byte)'w', (byte)'e', (byte)'b', (byte)'c', (byte)'i', (byte)'l', (byte)'V', (byte)'e', (byte)'r', (byte)'s', (byte)'i', (byte)'o', (byte)'n', 0x03, 0x00,
        0x0A, (byte)'w', (byte)'e', (byte)'b', (byte)'c', (byte)'i', (byte)'l', (byte)'S', (byte)'i', (byte)'z', (byte)'e', 0x03, 0x01,
        0x0D, (byte)'g', (byte)'e', (byte)'t', (byte)'W', (byte)'e', (byte)'b', (byte)'c', (byte)'i', (byte)'l', (byte)'S', (byte)'i', (byte)'z', (byte)'e', 0x00, 0x00,
        0x10, (byte)'g', (byte)'e', (byte)'t', (byte)'W', (byte)'e', (byte)'b', (byte)'c', (byte)'i', (byte)'l', (byte)'P', (byte)'a', (byte)'y', (byte)'l', (byte)'o', (byte)'a', (byte)'d', 0x00, 0x01
    ];
    private static readonly byte[] DefaultDataCountPayload = [0x02];
    private static readonly byte[] DefaultCodePayload =
    [
        0x02,
        0x0C, 0x00, 0x20, 0x00, 0x41, 0x00, 0x41, 0x04, 0xFC, 0x08, 0x00, 0x00, 0x0B,
        0x0C, 0x00, 0x20, 0x00, 0x41, 0x00, 0x20, 0x01, 0xFC, 0x08, 0x01, 0x00, 0x0B
    ];
    private static readonly byte[] DefaultCustomNamePayload =
    [
        0x04, (byte)'n', (byte)'a', (byte)'m', (byte)'e',
        0x02, 0x14, 0x02,
        0x00, 0x01, 0x00, 0x07, (byte)'d', (byte)'e', (byte)'s', (byte)'t', (byte)'P', (byte)'t', (byte)'r',
        0x01, 0x02, 0x00, 0x01, (byte)'d', 0x01, 0x01, (byte)'n'
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="bytes"/> begins with the WebAssembly binary magic and version 1 header.
    /// </summary>
    public static bool HasWasmMagic(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[..8].SequenceEqual(WasmMagicAndVersion);

    internal static bool HasWasmMagicInFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            var total = 0;
            while (total < 8)
            {
                var read = stream.Read(header[total..]);
                if (read <= 0)
                    return false;
                total += read;
            }

            return HasWasmMagic(header);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool IsWebcilInputPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (Path.GetExtension(path).Equals(".wasm", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!HasWasmMagicInFile(path))
            return false;

        try
        {
            return IsWebcilWasm(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="bytes"/> is a valid WebAssembly v1 module whose
    /// Data section (id 11) contains a <c>WbIL</c> (v0 or v1) Webcil payload.
    /// </summary>
    public static bool IsWebcilWasm(ReadOnlySpan<byte> bytes)
    {
        if (!HasWasmMagic(bytes))
            return false;

        var pos = 8;
        while (pos < bytes.Length)
        {
            var sectionId = bytes[pos++];
            if (sectionId > SectionDataCount)
                return false;

            if (!TryReadUleb128(bytes, ref pos, out var sectionSize))
                return false;
            if (sectionSize > (uint)(bytes.Length - pos))
                return false;

            var sectionPayload = bytes.Slice(pos, (int)sectionSize);
            if (sectionId == SectionData && TryFindWebcilSegment(sectionPayload, out _, out _, out _))
                return true;

            pos += (int)sectionSize;
        }

        return false;
    }

    /// <summary>
    /// Unwraps a WebAssembly Webcil (<c>.wasm</c>) binary into a valid PE32 image that <c>dnlib</c> and
    /// <see cref="PEReader"/> can load, capturing original container <see cref="WebcilMetadata"/> for re-wrapping.
    /// </summary>
    public static bool TryUnwrap(byte[] wasmBytes, out byte[] peBytes, out WebcilMetadata metadata)
    {
        peBytes = [];
        metadata = new WebcilMetadata();

        if (wasmBytes is null || !HasWasmMagic(wasmBytes))
            return false;

        if (!TryParseWasmSections(wasmBytes, out var sections))
            return false;

        byte[]? webcilPayload = null;
        var isActive = false;
        uint dataOffset = 0;

        foreach (var section in sections)
        {
            if (section.Id != SectionData)
                continue;

            if (TryFindWebcilSegment(section.Payload, out var payloadSpan, out isActive, out dataOffset))
            {
                webcilPayload = payloadSpan.ToArray();
                break;
            }
        }

        if (webcilPayload is null)
            return false;

        if (!TryParseWebcil(webcilPayload, out var wcHeader, out var wcSections))
            return false;

        TryReadMemoryLimits(sections, out var initialPages, out var maxPages);

        if (!TryBuildPeFromWebcil(webcilPayload, wcHeader, wcSections, out peBytes))
            return false;

        metadata = new WebcilMetadata
        {
            VersionMajor = wcHeader.VersionMajor,
            VersionMinor = wcHeader.VersionMinor,
            Reserved0 = wcHeader.Reserved0,
            TableBase = wcHeader.TableBase,
            IsActiveDataSegment = isActive,
            DataOffset = dataOffset,
            InitialMemoryPages = initialPages,
            MaxMemoryPages = maxPages,
            OriginalSections = sections
        };

        return true;
    }

    /// <summary>
    /// Converts a PE32 or PE32+ .NET assembly into a Webcil payload and wraps it in a valid <c>.wasm</c> container,
    /// preserving original container version/layout metadata when provided.
    /// </summary>
    public static byte[] Wrap(byte[] peBytes, WebcilMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(peBytes);
        if (peBytes.Length == 0)
            throw new ArgumentException("PE payload cannot be empty.", nameof(peBytes));

        var versionMajor = metadata?.VersionMajor ?? (ushort)0;
        var versionMinor = metadata?.VersionMinor ?? (ushort)0;
        var reserved0 = metadata?.Reserved0 ?? (ushort)0;
        var tableBase = metadata?.TableBase ?? 0u;
        if (versionMajor > 1)
            throw new NotSupportedException($"Unsupported Webcil major version: {versionMajor}.");

        var webcilPayload = BuildWebcilPayload(peBytes, versionMajor, versionMinor, reserved0, tableBase);

        if (metadata?.OriginalSections is { Count: > 0 } originalSections)
        {
            return WrapWithOriginalSections(webcilPayload, originalSections, metadata);
        }

        return WrapWithDefaultWasmTemplate(webcilPayload);
    }

    private static byte[] BuildWebcilPayload(
        byte[] peBytes,
        ushort versionMajor,
        ushort versionMinor,
        ushort reserved0,
        uint tableBase)
    {
        using var peStream = new MemoryStream(peBytes, writable: false);
        using var peReader = new PEReader(peStream, PEStreamOptions.LeaveOpen);

        var peHeaders = peReader.PEHeaders;
        var peHeader = peHeaders.PEHeader ?? throw new BadImageFormatException("Input is not a valid PE image.");
        var sectionHeaders = peHeaders.SectionHeaders;
        if (sectionHeaders.Length == 0)
            throw new BadImageFormatException("PE image contains no sections.");

        var headerSize = versionMajor >= 1 ? WebcilV1HeaderSize : WebcilV0HeaderSize;
        var sectionCount = checked((ushort)sectionHeaders.Length);
        var wcSectionsStart = headerSize + sectionCount * WebcilSectionHeaderSize;

        var wcSections = new WebcilSectionRecord[sectionHeaders.Length];
        var currentWcOffset = wcSectionsStart;
        for (var i = 0; i < sectionHeaders.Length; i++)
        {
            var sh = sectionHeaders[i];
            var rawSize = sh.SizeOfRawData;
            if (rawSize < 0 || sh.PointerToRawData < 0 ||
                (rawSize > 0 && (long)sh.PointerToRawData + rawSize > peBytes.Length))
            {
                throw new BadImageFormatException($"PE section '{sh.Name}' has out-of-range raw data.");
            }

            wcSections[i] = new WebcilSectionRecord(
                VirtualSize: unchecked((uint)sh.VirtualSize),
                VirtualAddress: unchecked((uint)sh.VirtualAddress),
                SizeOfRawData: unchecked((uint)rawSize),
                PointerToRawData: rawSize > 0 ? unchecked((uint)currentWcOffset) : 0u,
                PePointerToRawData: sh.PointerToRawData);

            currentWcOffset = checked(currentWcOffset + rawSize);
        }

        var webcil = new byte[currentWcOffset];
        var span = webcil.AsSpan();

        WebcilMagic.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], versionMajor);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], versionMinor);
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..10], sectionCount);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..12], reserved0);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], unchecked((uint)peHeader.CorHeaderTableDirectory.RelativeVirtualAddress));
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], unchecked((uint)peHeader.CorHeaderTableDirectory.Size));
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], unchecked((uint)peHeader.DebugTableDirectory.RelativeVirtualAddress));
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], unchecked((uint)peHeader.DebugTableDirectory.Size));
        if (versionMajor >= 1)
            BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], tableBase);

        for (var i = 0; i < wcSections.Length; i++)
        {
            var sec = wcSections[i];
            var secSpan = span.Slice(headerSize + i * WebcilSectionHeaderSize, WebcilSectionHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(secSpan[0..4], sec.VirtualSize);
            BinaryPrimitives.WriteUInt32LittleEndian(secSpan[4..8], sec.VirtualAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(secSpan[8..12], sec.SizeOfRawData);
            BinaryPrimitives.WriteUInt32LittleEndian(secSpan[12..16], sec.PointerToRawData);

            if (sec.SizeOfRawData > 0)
            {
                Buffer.BlockCopy(
                    peBytes,
                    sec.PePointerToRawData,
                    webcil,
                    (int)sec.PointerToRawData,
                    (int)sec.SizeOfRawData);
            }
        }

        var debugDir = peHeader.DebugTableDirectory;
        if (debugDir.RelativeVirtualAddress != 0 && debugDir.Size > 0)
        {
            var debugEntries = peReader.ReadDebugDirectory();
            if (debugEntries.Length > 0 &&
                TryMapRvaToWebcilOffset(wcSections, unchecked((uint)debugDir.RelativeVirtualAddress), out var wcDebugOffset))
            {
                for (var i = 0; i < debugEntries.Length; i++)
                {
                    var entry = debugEntries[i];
                    var entryOffset = wcDebugOffset + i * PeDebugEntrySize;
                    if (entryOffset + PeDebugEntrySize > webcil.Length)
                        break;

                    var fixedDataPointer = entry.DataPointer;
                    if (entry.Type != DebugDirectoryEntryType.Reproducible &&
                        entry.DataPointer != 0 &&
                        entry.DataSize != 0 &&
                        TryMapPeOffsetToWebcilOffset(wcSections, entry.DataPointer, out var mappedWcPointer))
                    {
                        fixedDataPointer = mappedWcPointer;
                    }

                    var entrySpan = span.Slice(entryOffset, PeDebugEntrySize);
                    BinaryPrimitives.WriteUInt32LittleEndian(entrySpan[0..4], 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(entrySpan[4..8], entry.Stamp);
                    BinaryPrimitives.WriteUInt16LittleEndian(entrySpan[8..10], entry.MajorVersion);
                    BinaryPrimitives.WriteUInt16LittleEndian(entrySpan[10..12], entry.MinorVersion);
                    BinaryPrimitives.WriteUInt32LittleEndian(entrySpan[12..16], unchecked((uint)entry.Type));
                    BinaryPrimitives.WriteInt32LittleEndian(entrySpan[16..20], entry.DataSize);
                    BinaryPrimitives.WriteInt32LittleEndian(entrySpan[20..24], entry.DataRelativeVirtualAddress);
                    BinaryPrimitives.WriteInt32LittleEndian(entrySpan[24..28], fixedDataPointer);
                }
            }
        }

        return webcil;
    }

    private static byte[] WrapWithDefaultWasmTemplate(byte[] webcilPayload)
    {
        var globalPayload = BuildDefaultGlobalSectionPayload(webcilPayload.Length);
        var sections = new List<WasmSection>
        {
            new(SectionType, DefaultTypePayload),
            new(SectionImport, DefaultImportPayload),
            new(SectionFunction, DefaultFunctionPayload),
            new(SectionGlobal, globalPayload),
            new(SectionExport, DefaultExportPayload),
            new(SectionDataCount, DefaultDataCountPayload),
            new(SectionCode, DefaultCodePayload),
            new(SectionData, []),
            new(SectionCustom, DefaultCustomNamePayload)
        };

        return AssembleWasmModule(sections, webcilPayload, isActive: false, dataOffset: 0);
    }

    private static byte[] WrapWithOriginalSections(
        byte[] webcilPayload,
        IReadOnlyList<WasmSection> originalSections,
        WebcilMetadata metadata)
    {
        var webcilSizeGlobalIndex = FindExportedGlobalIndex(originalSections, "webcilSize");
        var hasValidImports = TryCountImportedGlobals(originalSections, out var importedGlobalCount);
        var requiredPages = ComputeRequiredPages(metadata.DataOffset, webcilPayload.Length);

        var updated = new List<WasmSection>(originalSections.Count + 1);
        var hasDataSection = false;

        foreach (var section in originalSections)
        {
            switch (section.Id)
            {
                case SectionMemory:
                    updated.Add(new WasmSection(SectionMemory, UpdateMemorySectionPayload(section.Payload, requiredPages)));
                    break;
                case SectionGlobal when webcilSizeGlobalIndex.HasValue && hasValidImports:
                    updated.Add(new WasmSection(
                        SectionGlobal,
                        UpdateGlobalSectionSize(section.Payload, webcilSizeGlobalIndex.Value, importedGlobalCount, webcilPayload.Length)));
                    break;
                case SectionData:
                    hasDataSection = true;
                    updated.Add(section);
                    break;
                case SectionDataCount when !metadata.IsActiveDataSegment:
                    updated.Add(new WasmSection(SectionDataCount, DefaultDataCountPayload));
                    break;
                default:
                    updated.Add(section);
                    break;
            }
        }

        if (!hasDataSection)
            updated.Add(new WasmSection(SectionData, []));

        return AssembleWasmModule(updated, webcilPayload, metadata.IsActiveDataSegment, metadata.DataOffset);
    }

    private static byte[] AssembleWasmModule(
        IReadOnlyList<WasmSection> sections,
        byte[] webcilPayload,
        bool isActive,
        uint dataOffset)
    {
        using var output = new MemoryStream(checked(webcilPayload.Length + 512));
        output.Write(WasmMagicAndVersion);

        foreach (var section in sections)
        {
            if (section.Id == SectionData)
            {
                if (isActive)
                {
                    var activePayload = BuildUpdatedActiveDataSectionPayload(section.Payload, webcilPayload, dataOffset);
                    WriteSection(output, SectionData, activePayload);
                }
                else
                {
                    WriteAlignedPassiveDataSection(output, webcilPayload);
                }
            }
            else
            {
                WriteSection(output, section.Id, section.Payload);
            }
        }

        return output.ToArray();
    }

    private static void WriteSection(Stream output, byte id, ReadOnlySpan<byte> payload)
    {
        output.WriteByte(id);
        WriteUleb128(output, (uint)payload.Length);
        output.Write(payload);
    }

    private static void WriteAlignedPassiveDataSection(Stream output, byte[] webcilPayload)
    {
        var sectionStartOffset = (int)output.Position;
        var payloadLength = (uint)webcilPayload.Length;
        var seg1SizeBytesLen = GetUleb128Length(payloadLength);
        var seg1HeaderLen = 1 + seg1SizeBytesLen;

        // Solve for segment 0 padding (0..7 bytes) so segment 1's payload begins 4-byte aligned in the .wasm stream.
        var chosenPad = 0;
        var chosenSectionContentLen = 0u;
        for (var pad = 0; pad < 8; pad++)
        {
            var seg0Len = 4u + (uint)pad;
            var seg0SizeBytesLen = GetUleb128Length(seg0Len);
            // segCount(1) + seg0Flag(1) + seg0SizeLen + seg0Len + seg1HeaderLen + payloadLen
            var contentLen = checked(1u + 1u + (uint)seg0SizeBytesLen + seg0Len + (uint)seg1HeaderLen + payloadLength);
            var sectionHeaderLen = 1 + GetUleb128Length(contentLen);
            var seg1PayloadOffset = sectionStartOffset + sectionHeaderLen + 1 + 1 + seg0SizeBytesLen + (int)seg0Len + seg1HeaderLen;
            if (seg1PayloadOffset % 4 == 0)
            {
                chosenPad = pad;
                chosenSectionContentLen = contentLen;
                break;
            }
        }

        output.WriteByte(SectionData);
        WriteUleb128(output, chosenSectionContentLen);
        output.WriteByte(2); // 2 passive segments

        // Segment 0: passive (1), length = 4 + chosenPad, uint32 payloadLength + zero padding
        output.WriteByte(1);
        WriteUleb128(output, 4u + (uint)chosenPad);
        Span<byte> sizeBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, payloadLength);
        output.Write(sizeBytes);
        for (var i = 0; i < chosenPad; i++)
            output.WriteByte(0);

        // Segment 1: passive (1), length = payloadLength, WbIL payload
        output.WriteByte(1);
        WriteUleb128(output, payloadLength);
        output.Write(webcilPayload);
    }

    private static byte[] BuildUpdatedActiveDataSectionPayload(
        byte[] originalDataPayload,
        byte[] webcilPayload,
        uint dataOffset)
    {
        using var ms = new MemoryStream(webcilPayload.Length + 64);

        if (originalDataPayload.Length > 0 && TryParseDataSegments(originalDataPayload, out var segments))
        {
            WriteUleb128(ms, (uint)segments.Count);
            var replaced = false;
            foreach (var seg in segments)
            {
                var isTarget = !replaced && StartsWithWebcilMagic(seg.Data);
                var data = isTarget ? webcilPayload : seg.Data;
                if (isTarget)
                    replaced = true;

                WriteUleb128(ms, seg.Flags);
                if (seg.Flags == 2)
                    WriteUleb128(ms, seg.MemoryIndex);
                if (seg.Flags is 0 or 2)
                    ms.Write(seg.InitExpr);
                WriteUleb128(ms, (uint)data.Length);
                ms.Write(data);
            }

            if (replaced)
                return ms.ToArray();
            ms.SetLength(0);
        }

        // Single active segment at dataOffset
        ms.WriteByte(1); // 1 segment
        ms.WriteByte(0); // active, memidx 0
        ms.WriteByte(0x41); // i32.const
        WriteSleb128(ms, unchecked((int)dataOffset));
        ms.WriteByte(0x0B); // end
        WriteUleb128(ms, (uint)webcilPayload.Length);
        ms.Write(webcilPayload);
        return ms.ToArray();
    }

    private static byte[] BuildDefaultGlobalSectionPayload(int webcilPayloadSize)
    {
        using var ms = new MemoryStream(24);
        ms.WriteByte(2); // 2 globals
        // global 0: webcilVersion = 0 (const i32)
        ms.Write([0x7F, 0x00, 0x41, 0x00, 0x0B]);
        // global 1: webcilSize = webcilPayloadSize (const i32)
        ms.WriteByte(0x7F);
        ms.WriteByte(0x00);
        ms.WriteByte(0x41);
        WriteSleb128(ms, webcilPayloadSize);
        ms.WriteByte(0x0B);
        return ms.ToArray();
    }

    private static byte[] UpdateGlobalSectionSize(
        byte[] originalPayload,
        uint targetGlobalIndex,
        uint importedGlobalCount,
        int newSize)
    {
        if (targetGlobalIndex < importedGlobalCount)
            return originalPayload;

        var definedGlobalIndex = targetGlobalIndex - importedGlobalCount;
        var span = originalPayload.AsSpan();
        var pos = 0;
        if (!TryReadUleb128(span, ref pos, out var count) || definedGlobalIndex >= count)
            return originalPayload;

        using var ms = new MemoryStream(originalPayload.Length + 8);
        WriteUleb128(ms, count);

        for (uint i = 0; i < count; i++)
        {
            if (pos + 2 > span.Length)
                return originalPayload;

            var valType = span[pos++];
            var mutability = span[pos++];
            var exprStart = pos;
            if (!TrySkipInitExpr(span, ref pos, out _))
                return originalPayload;
            var exprLen = pos - exprStart;

            ms.WriteByte(valType);
            ms.WriteByte(mutability);
            if (i == definedGlobalIndex && valType == 0x7F)
            {
                ms.WriteByte(0x41); // i32.const
                WriteSleb128(ms, newSize);
                ms.WriteByte(0x0B); // end
            }
            else
            {
                ms.Write(span.Slice(exprStart, exprLen));
            }
        }

        return ms.ToArray();
    }

    private static byte[] UpdateMemorySectionPayload(byte[] originalPayload, uint requiredPages)
    {
        var span = originalPayload.AsSpan();
        var pos = 0;
        if (!TryReadUleb128(span, ref pos, out var count) || count == 0)
            return originalPayload;

        using var ms = new MemoryStream(originalPayload.Length + 8);
        WriteUleb128(ms, count);

        for (uint i = 0; i < count; i++)
        {
            if (!TryReadUleb128(span, ref pos, out var flags))
                return originalPayload;
            if (!TryReadUleb128(span, ref pos, out var initial))
                return originalPayload;

            uint max = 0;
            var hasMax = (flags & 0x01) != 0;
            if (hasMax && !TryReadUleb128(span, ref pos, out max))
                return originalPayload;

            if (i == 0)
            {
                initial = Math.Max(initial, requiredPages);
                if (hasMax)
                    max = Math.Max(max, initial);
            }

            WriteUleb128(ms, flags);
            WriteUleb128(ms, initial);
            if (hasMax)
                WriteUleb128(ms, max);
        }

        return ms.ToArray();
    }

    private static uint ComputeRequiredPages(uint dataOffset, int payloadLength)
    {
        var end = (long)dataOffset + payloadLength;
        if (end <= 0)
            return 1;
        return checked((uint)((end + WasmPageSize - 1) / WasmPageSize));
    }

    private static uint? FindExportedGlobalIndex(IReadOnlyList<WasmSection> sections, string exportName)
    {
        foreach (var section in sections)
        {
            if (section.Id != SectionExport)
                continue;

            var span = section.Payload.AsSpan();
            var pos = 0;
            if (!TryReadUleb128(span, ref pos, out var count))
                return null;

            for (uint i = 0; i < count; i++)
            {
                if (!TryReadUleb128(span, ref pos, out var nameLen) || nameLen > (uint)(span.Length - pos))
                    return null;

                var name = Encoding.UTF8.GetString(span.Slice(pos, (int)nameLen));
                pos += (int)nameLen;
                if (pos >= span.Length)
                    return null;

                var kind = span[pos++];
                if (!TryReadUleb128(span, ref pos, out var index))
                    return null;

                if (kind == 0x03 && string.Equals(name, exportName, StringComparison.Ordinal))
                    return index;
            }
        }

        return null;
    }

    private static bool TryParseWasmSections(ReadOnlySpan<byte> bytes, out List<WasmSection> sections)
    {
        sections = [];
        var pos = 8;
        while (pos < bytes.Length)
        {
            var id = bytes[pos++];
            if (id > SectionDataCount)
                return false;

            if (!TryReadUleb128(bytes, ref pos, out var size) || size > (uint)(bytes.Length - pos))
                return false;

            var payload = bytes.Slice(pos, (int)size).ToArray();
            sections.Add(new WasmSection(id, payload));
            pos += (int)size;
        }

        return sections.Count > 0;
    }

    private static bool TryCountImportedGlobals(IReadOnlyList<WasmSection> sections, out uint importedGlobalCount)
    {
        importedGlobalCount = 0;
        foreach (var section in sections)
        {
            if (section.Id != SectionImport)
                continue;

            if (!TryScanImportSection(section.Payload, out var sectionImportedGlobals, out _, out _, out _))
                return false;

            var sum = (ulong)importedGlobalCount + sectionImportedGlobals;
            if (sum > uint.MaxValue)
                return false;
            importedGlobalCount = (uint)sum;
        }

        return true;
    }

    private static void TryReadMemoryLimits(
        IReadOnlyList<WasmSection> sections,
        out uint initialPages,
        out uint? maxPages)
    {
        initialPages = 1;
        maxPages = null;

        foreach (var section in sections)
        {
            if (section.Id == SectionMemory)
            {
                var span = section.Payload.AsSpan();
                var pos = 0;
                if (TryReadUleb128(span, ref pos, out var count) && count > 0 &&
                    TryReadUleb128(span, ref pos, out var flags) &&
                    TryReadUleb128(span, ref pos, out var init))
                {
                    initialPages = init;
                    if ((flags & 0x01) != 0 && TryReadUleb128(span, ref pos, out var max))
                        maxPages = max;
                    return;
                }
            }
        }

        foreach (var section in sections)
        {
            if (section.Id != SectionImport)
                continue;

            if (TryScanImportSection(section.Payload, out _, out var foundMemory, out var init, out var max) && foundMemory)
            {
                initialPages = init;
                maxPages = max;
                return;
            }
        }
    }

    private static bool TryScanImportSection(
        ReadOnlySpan<byte> span,
        out uint importedGlobalCount,
        out bool foundMemory,
        out uint memoryInit,
        out uint? memoryMax)
    {
        importedGlobalCount = 0;
        foundMemory = false;
        memoryInit = 1;
        memoryMax = null;

        var pos = 0;
        if (!TryReadUleb128(span, ref pos, out var count))
            return false;

        for (uint i = 0; i < count; i++)
        {
            if (!TryReadUleb128(span, ref pos, out var modLen) || modLen > (uint)(span.Length - pos))
                return false;
            pos += (int)modLen;
            if (!TryReadUleb128(span, ref pos, out var nameLen) || nameLen > (uint)(span.Length - pos))
                return false;
            pos += (int)nameLen;
            if (pos >= span.Length)
                return false;

            var kind = span[pos++];
            switch (kind)
            {
                case 0x00: // func typeidx
                    if (!TryReadUleb128(span, ref pos, out _)) return false;
                    break;
                case 0x01: // table reftype + limits
                    if (pos >= span.Length) return false;
                    pos++;
                    if (!TrySkipLimits(span, ref pos, out _, out _)) return false;
                    break;
                case 0x02: // memory limits
                    if (!TrySkipLimits(span, ref pos, out var init, out var max))
                        return false;
                    if (!foundMemory)
                    {
                        foundMemory = true;
                        memoryInit = init;
                        memoryMax = max;
                    }
                    break;
                case 0x03: // global valtype + mut
                    if (pos + 2 > span.Length) return false;
                    pos += 2;
                    importedGlobalCount++;
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool TrySkipLimits(ReadOnlySpan<byte> span, ref int pos, out uint initial, out uint? max)
    {
        initial = 0;
        max = null;
        if (!TryReadUleb128(span, ref pos, out var flags) || !TryReadUleb128(span, ref pos, out initial))
            return false;
        if ((flags & 0x01) != 0)
        {
            if (!TryReadUleb128(span, ref pos, out var m))
                return false;
            max = m;
        }
        return true;
    }

    private static bool TryFindWebcilSegment(
        ReadOnlySpan<byte> dataSectionPayload,
        out ReadOnlySpan<byte> webcilPayload,
        out bool isActive,
        out uint dataOffset)
    {
        webcilPayload = default;
        isActive = false;
        dataOffset = 0;

        var pos = 0;
        if (!TryReadUleb128(dataSectionPayload, ref pos, out var segmentCount) || segmentCount == 0)
            return false;

        for (uint i = 0; i < segmentCount; i++)
        {
            if (!TryReadUleb128(dataSectionPayload, ref pos, out var flags))
                return false;

            var segActive = false;
            uint segOffset = 0;
            switch (flags)
            {
                case 0:
                    segActive = true;
                    if (!TrySkipInitExpr(dataSectionPayload, ref pos, out var constOffset))
                        return false;
                    segOffset = constOffset;
                    break;
                case 1:
                    segActive = false;
                    break;
                case 2:
                    segActive = true;
                    if (!TryReadUleb128(dataSectionPayload, ref pos, out _))
                        return false;
                    if (!TrySkipInitExpr(dataSectionPayload, ref pos, out var constOffset2))
                        return false;
                    segOffset = constOffset2;
                    break;
                default:
                    return false;
            }

            if (!TryReadUleb128(dataSectionPayload, ref pos, out var segSize) ||
                segSize > (uint)(dataSectionPayload.Length - pos))
            {
                return false;
            }

            var segData = dataSectionPayload.Slice(pos, (int)segSize);
            pos += (int)segSize;

            if (StartsWithWebcilMagic(segData))
            {
                webcilPayload = segData;
                isActive = segActive;
                dataOffset = segOffset;
                return true;
            }
        }

        return false;
    }

    private readonly record struct ParsedDataSegment(uint Flags, uint MemoryIndex, byte[] InitExpr, byte[] Data);

    private static bool TryParseDataSegments(ReadOnlySpan<byte> dataSectionPayload, out List<ParsedDataSegment> segments)
    {
        segments = [];
        var pos = 0;
        if (!TryReadUleb128(dataSectionPayload, ref pos, out var segmentCount) || segmentCount == 0)
            return false;

        for (uint i = 0; i < segmentCount; i++)
        {
            if (!TryReadUleb128(dataSectionPayload, ref pos, out var flags))
                return false;

            uint memIndex = 0;
            var initExpr = Array.Empty<byte>();
            switch (flags)
            {
                case 0:
                {
                    var exprStart = pos;
                    if (!TrySkipInitExpr(dataSectionPayload, ref pos, out _))
                        return false;
                    initExpr = dataSectionPayload[exprStart..pos].ToArray();
                    break;
                }
                case 1:
                    break;
                case 2:
                {
                    if (!TryReadUleb128(dataSectionPayload, ref pos, out memIndex))
                        return false;
                    var exprStart = pos;
                    if (!TrySkipInitExpr(dataSectionPayload, ref pos, out _))
                        return false;
                    initExpr = dataSectionPayload[exprStart..pos].ToArray();
                    break;
                }
                default:
                    return false;
            }

            if (!TryReadUleb128(dataSectionPayload, ref pos, out var segSize) ||
                segSize > (uint)(dataSectionPayload.Length - pos))
            {
                return false;
            }

            var data = dataSectionPayload.Slice(pos, (int)segSize).ToArray();
            pos += (int)segSize;
            segments.Add(new ParsedDataSegment(flags, memIndex, initExpr, data));
        }

        return true;
    }

    private static bool StartsWithWebcilMagic(ReadOnlySpan<byte> data)
    {
        if (data.Length < WebcilV0HeaderSize || !data[..4].SequenceEqual(WebcilMagic))
            return false;

        var versionMajor = BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]);
        if (versionMajor > 1)
            return false;

        var headerSize = versionMajor >= 1 ? WebcilV1HeaderSize : WebcilV0HeaderSize;
        if (data.Length < headerSize)
            return false;

        var coffSections = BinaryPrimitives.ReadUInt16LittleEndian(data[8..10]);
        return coffSections > 0 && (long)headerSize + (long)coffSections * WebcilSectionHeaderSize <= data.Length;
    }

    private readonly record struct ParsedWebcilHeader(
        ushort VersionMajor,
        ushort VersionMinor,
        ushort CoffSections,
        ushort Reserved0,
        uint CliHeaderRva,
        uint CliHeaderSize,
        uint DebugRva,
        uint DebugSize,
        uint TableBase);

    private readonly record struct WebcilSectionRecord(
        uint VirtualSize,
        uint VirtualAddress,
        uint SizeOfRawData,
        uint PointerToRawData,
        int PePointerToRawData = 0);

    private static bool TryParseWebcil(
        ReadOnlySpan<byte> wc,
        out ParsedWebcilHeader header,
        out WebcilSectionRecord[] sections)
    {
        header = default;
        sections = [];

        if (!StartsWithWebcilMagic(wc))
            return false;

        var versionMajor = BinaryPrimitives.ReadUInt16LittleEndian(wc[4..6]);
        var versionMinor = BinaryPrimitives.ReadUInt16LittleEndian(wc[6..8]);
        var coffSections = BinaryPrimitives.ReadUInt16LittleEndian(wc[8..10]);
        var reserved0 = BinaryPrimitives.ReadUInt16LittleEndian(wc[10..12]);
        var cliRva = BinaryPrimitives.ReadUInt32LittleEndian(wc[12..16]);
        var cliSize = BinaryPrimitives.ReadUInt32LittleEndian(wc[16..20]);
        var debugRva = BinaryPrimitives.ReadUInt32LittleEndian(wc[20..24]);
        var debugSize = BinaryPrimitives.ReadUInt32LittleEndian(wc[24..28]);
        var tableBase = versionMajor >= 1 ? BinaryPrimitives.ReadUInt32LittleEndian(wc[28..32]) : 0u;
        var headerSize = versionMajor >= 1 ? WebcilV1HeaderSize : WebcilV0HeaderSize;

        header = new ParsedWebcilHeader(versionMajor, versionMinor, coffSections, reserved0, cliRva, cliSize, debugRva, debugSize, tableBase);
        sections = new WebcilSectionRecord[coffSections];

        for (var i = 0; i < coffSections; i++)
        {
            var secSpan = wc.Slice(headerSize + i * WebcilSectionHeaderSize, WebcilSectionHeaderSize);
            var vsize = BinaryPrimitives.ReadUInt32LittleEndian(secSpan[0..4]);
            var vaddr = BinaryPrimitives.ReadUInt32LittleEndian(secSpan[4..8]);
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(secSpan[8..12]);
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(secSpan[12..16]);

            if ((ulong)rawPtr + rawSize > (ulong)wc.Length)
                return false;

            sections[i] = new WebcilSectionRecord(vsize, vaddr, rawSize, rawPtr);
        }

        return true;
    }

    private static bool TryBuildPeFromWebcil(
        ReadOnlySpan<byte> wc,
        ParsedWebcilHeader header,
        WebcilSectionRecord[] wcSections,
        out byte[] peBytes)
    {
        peBytes = [];
        if (wcSections.Length == 0)
            return false;

        var sectionAlignment = DetermineSectionAlignment(wcSections);
        var headersRawSize64 = (ulong)PeDosStubSize + 4 + PeCoffHeaderSize + Pe32OptionalHeaderSize + (ulong)wcSections.Length * PeSectionHeaderSize;
        if (headersRawSize64 > uint.MaxValue ||
            !TryAlignUp((uint)headersRawSize64, PeFileAlignment, out var sizeOfHeaders) ||
            sizeOfHeaders > int.MaxValue)
        {
            return false;
        }

        var peSectionPointers = new uint[wcSections.Length];
        var peSectionRawSizes = new uint[wcSections.Length];
        var peSectionIsCode = new bool[wcSections.Length];
        var peSectionNames = new string[wcSections.Length];

        ulong currentFileOffset64 = sizeOfHeaders;
        uint maxVaEnd = sizeOfHeaders;
        ulong sizeOfCode64 = 0;
        ulong sizeOfInitData64 = 0;
        uint baseOfCode = 0;
        uint baseOfData = 0;

        for (var i = 0; i < wcSections.Length; i++)
        {
            var sec = wcSections[i];
            uint alignedRaw = 0;
            if (sec.SizeOfRawData != 0 && !TryAlignUp(sec.SizeOfRawData, PeFileAlignment, out alignedRaw))
                return false;
            if (currentFileOffset64 > (ulong)int.MaxValue - alignedRaw)
                return false;

            peSectionRawSizes[i] = alignedRaw;
            peSectionPointers[i] = alignedRaw > 0 ? (uint)currentFileOffset64 : 0u;
            currentFileOffset64 += alignedRaw;

            var vaSpan = Math.Max(sec.VirtualSize, sec.SizeOfRawData);
            var vaEnd64 = (ulong)sec.VirtualAddress + vaSpan;
            if (vaEnd64 > uint.MaxValue)
                return false;
            var vaEnd = (uint)vaEnd64;
            if (vaEnd > maxVaEnd)
                maxVaEnd = vaEnd;

            var containsCli = (ulong)header.CliHeaderRva >= sec.VirtualAddress &&
                              (ulong)header.CliHeaderRva < vaEnd64;
            if (containsCli || i == 0)
            {
                peSectionIsCode[i] = true;
                peSectionNames[i] = ".text";
                sizeOfCode64 += alignedRaw;
                if (sizeOfCode64 > uint.MaxValue)
                    return false;
                if (baseOfCode == 0)
                    baseOfCode = sec.VirtualAddress;
            }
            else
            {
                peSectionNames[i] = i == wcSections.Length - 1 && sec.SizeOfRawData <= 0x200 ? ".reloc" : i == 1 ? ".rsrc" : $".sec{i}";
                sizeOfInitData64 += alignedRaw;
                if (sizeOfInitData64 > uint.MaxValue)
                    return false;
                if (baseOfData == 0)
                    baseOfData = sec.VirtualAddress;
            }
        }

        if (!TryAlignUp(maxVaEnd, sectionAlignment, out var sizeOfImage) ||
            currentFileOffset64 > int.MaxValue)
        {
            return false;
        }

        var sizeOfCode = (uint)sizeOfCode64;
        var sizeOfInitData = (uint)sizeOfInitData64;
        var currentFileOffset = (int)currentFileOffset64;
        peBytes = new byte[currentFileOffset];
        var pe = peBytes.AsSpan();

        // DOS header
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt16LittleEndian(pe[2..4], 0x0090);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[4..6], 0x0003);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[8..10], 0x0004);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[12..14], 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[16..18], 0x00B8);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[24..26], 0x0040);
        BinaryPrimitives.WriteUInt32LittleEndian(pe[0x3C..0x40], PeDosStubSize);

        // PE\0\0 signature
        var ntOffset = PeDosStubSize;
        pe[ntOffset] = (byte)'P';
        pe[ntOffset + 1] = (byte)'E';

        // COFF header (20 bytes)
        var coff = pe.Slice(ntOffset + 4, PeCoffHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[0..2], 0x014C); // i386
        BinaryPrimitives.WriteUInt16LittleEndian(coff[2..4], (ushort)wcSections.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[16..18], Pe32OptionalHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[18..20], 0x2022); // ExecutableImage | LargeAddressAware | Dll

        // PE32 Optional Header (224 bytes)
        var opt = pe.Slice(ntOffset + 4 + PeCoffHeaderSize, Pe32OptionalHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(opt[0..2], 0x010B); // PE32
        opt[2] = 0x30; // MajorLinkerVersion
        BinaryPrimitives.WriteUInt32LittleEndian(opt[4..8], sizeOfCode);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[8..12], sizeOfInitData);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[20..24], baseOfCode);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[24..28], baseOfData);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[28..32], 0x10000000); // ImageBase
        BinaryPrimitives.WriteUInt32LittleEndian(opt[32..36], sectionAlignment);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[36..40], PeFileAlignment);
        BinaryPrimitives.WriteUInt16LittleEndian(opt[40..42], 4); // MajorOperatingSystemVersion
        BinaryPrimitives.WriteUInt16LittleEndian(opt[48..50], 4); // MajorSubsystemVersion
        BinaryPrimitives.WriteUInt32LittleEndian(opt[56..60], sizeOfImage);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[60..64], sizeOfHeaders);
        BinaryPrimitives.WriteUInt16LittleEndian(opt[68..70], 3); // WindowsCui
        BinaryPrimitives.WriteUInt16LittleEndian(opt[70..72], 0x8540); // DynamicBase | NxCompat | NoSeh | TerminalServerAware
        BinaryPrimitives.WriteUInt32LittleEndian(opt[72..76], 0x00100000); // SizeOfStackReserve
        BinaryPrimitives.WriteUInt32LittleEndian(opt[76..80], 0x00001000); // SizeOfStackCommit
        BinaryPrimitives.WriteUInt32LittleEndian(opt[80..84], 0x00100000); // SizeOfHeapReserve
        BinaryPrimitives.WriteUInt32LittleEndian(opt[84..88], 0x00001000); // SizeOfHeapCommit
        BinaryPrimitives.WriteUInt32LittleEndian(opt[92..96], 16); // NumberOfRvaAndSizes

        // DataDirectory[6] = Debug (offset 96 + 6 * 8 = 144)
        BinaryPrimitives.WriteUInt32LittleEndian(opt[144..148], header.DebugRva);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[148..152], header.DebugSize);
        // DataDirectory[14] = CLR Runtime Header (offset 96 + 14 * 8 = 208)
        BinaryPrimitives.WriteUInt32LittleEndian(opt[208..212], header.CliHeaderRva);
        BinaryPrimitives.WriteUInt32LittleEndian(opt[212..216], header.CliHeaderSize);

        // Section headers & data copy
        var secTableOffset = ntOffset + 4 + PeCoffHeaderSize + Pe32OptionalHeaderSize;
        for (var i = 0; i < wcSections.Length; i++)
        {
            var sec = wcSections[i];
            var sh = pe.Slice(secTableOffset + i * PeSectionHeaderSize, PeSectionHeaderSize);
            var nameBytes = Encoding.ASCII.GetBytes(peSectionNames[i]);
            nameBytes.AsSpan(0, Math.Min(nameBytes.Length, 8)).CopyTo(sh[..8]);

            BinaryPrimitives.WriteUInt32LittleEndian(sh[8..12], sec.VirtualSize);
            BinaryPrimitives.WriteUInt32LittleEndian(sh[12..16], sec.VirtualAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(sh[16..20], peSectionRawSizes[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(sh[20..24], peSectionPointers[i]);
            var characteristics = peSectionIsCode[i]
                ? 0x60000020u // CNT_CODE | MEM_EXECUTE | MEM_READ
                : peSectionNames[i] == ".reloc"
                    ? 0x42000040u // CNT_INITIALIZED_DATA | MEM_DISCARDABLE | MEM_READ
                    : 0x40000040u; // CNT_INITIALIZED_DATA | MEM_READ
            BinaryPrimitives.WriteUInt32LittleEndian(sh[36..40], characteristics);

            if (sec.SizeOfRawData > 0)
            {
                wc.Slice((int)sec.PointerToRawData, (int)sec.SizeOfRawData)
                    .CopyTo(pe.Slice((int)peSectionPointers[i], (int)sec.SizeOfRawData));
            }
        }

        // Fix up Debug Directory PointerToRawData entries from Webcil offsets to PE file offsets.
        if (header.DebugRva != 0 && header.DebugSize >= PeDebugEntrySize &&
            TryMapRvaToPeOffset(wcSections, peSectionPointers, header.DebugRva, out var debugPeOffset))
        {
            var maxEntriesByPe = (uint)Math.Max(0, pe.Length - debugPeOffset) / PeDebugEntrySize;
            var entryCount = Math.Min(header.DebugSize / PeDebugEntrySize, maxEntriesByPe);
            for (uint i = 0; i < entryCount; i++)
            {
                var entryOffset = debugPeOffset + (int)i * PeDebugEntrySize;
                if (entryOffset + PeDebugEntrySize > pe.Length)
                    break;

                var entrySpan = pe.Slice(entryOffset, PeDebugEntrySize);
                var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(entrySpan[16..20]);
                var addrOfRawData = BinaryPrimitives.ReadUInt32LittleEndian(entrySpan[20..24]);
                var ptrToRawData = BinaryPrimitives.ReadUInt32LittleEndian(entrySpan[24..28]);

                if (dataSize == 0 || ptrToRawData == 0)
                    continue;

                if (addrOfRawData != 0 && TryMapRvaToPeOffset(wcSections, peSectionPointers, addrOfRawData, out var mappedByRva))
                {
                    BinaryPrimitives.WriteInt32LittleEndian(entrySpan[24..28], mappedByRva);
                }
                else if (TryMapWebcilOffsetToPeOffset(wcSections, peSectionPointers, ptrToRawData, out var mappedByOffset))
                {
                    BinaryPrimitives.WriteInt32LittleEndian(entrySpan[24..28], mappedByOffset);
                }
            }
        }

        return true;
    }

    private static uint DetermineSectionAlignment(WebcilSectionRecord[] sections)
    {
        var allAligned2000 = true;
        var allAligned1000 = true;
        foreach (var s in sections)
        {
            if (s.VirtualAddress == 0)
                continue;
            if (s.VirtualAddress % 0x2000 != 0)
                allAligned2000 = false;
            if (s.VirtualAddress % 0x1000 != 0)
                allAligned1000 = false;
        }

        if (allAligned2000)
            return 0x2000;
        if (allAligned1000)
            return 0x1000;
        return PeFileAlignment;
    }

    private static bool TryMapRvaToWebcilOffset(WebcilSectionRecord[] sections, uint rva, out int offset)
    {
        foreach (var s in sections)
        {
            if (s.SizeOfRawData > 0 && rva >= s.VirtualAddress && rva - s.VirtualAddress < s.SizeOfRawData)
            {
                offset = checked((int)(s.PointerToRawData + (rva - s.VirtualAddress)));
                return true;
            }
        }

        offset = 0;
        return false;
    }

    private static bool TryMapPeOffsetToWebcilOffset(WebcilSectionRecord[] sections, int peOffset, out int wcOffset)
    {
        foreach (var s in sections)
        {
            if (s.SizeOfRawData > 0 && peOffset >= s.PePointerToRawData && peOffset < s.PePointerToRawData + (int)s.SizeOfRawData)
            {
                wcOffset = checked((int)s.PointerToRawData + (peOffset - s.PePointerToRawData));
                return true;
            }
        }

        wcOffset = 0;
        return false;
    }

    private static bool TryMapRvaToPeOffset(WebcilSectionRecord[] wcSections, uint[] pePointers, uint rva, out int peOffset)
    {
        for (var i = 0; i < wcSections.Length; i++)
        {
            var s = wcSections[i];
            if (s.SizeOfRawData > 0 && rva >= s.VirtualAddress && rva - s.VirtualAddress < s.SizeOfRawData)
            {
                peOffset = checked((int)(pePointers[i] + (rva - s.VirtualAddress)));
                return true;
            }
        }

        peOffset = 0;
        return false;
    }

    private static bool TryMapWebcilOffsetToPeOffset(WebcilSectionRecord[] wcSections, uint[] pePointers, uint wcOffset, out int peOffset)
    {
        for (var i = 0; i < wcSections.Length; i++)
        {
            var s = wcSections[i];
            if (s.SizeOfRawData > 0 && wcOffset >= s.PointerToRawData && wcOffset - s.PointerToRawData < s.SizeOfRawData)
            {
                peOffset = checked((int)(pePointers[i] + (wcOffset - s.PointerToRawData)));
                return true;
            }
        }

        peOffset = 0;
        return false;
    }

    private static bool TryAlignUp(uint value, uint alignment, out uint aligned)
    {
        var mask = (ulong)alignment - 1;
        var result = ((ulong)value + mask) & ~mask;
        if (result > uint.MaxValue)
        {
            aligned = 0;
            return false;
        }

        aligned = (uint)result;
        return true;
    }

    private static bool TryReadUleb128(ReadOnlySpan<byte> data, ref int pos, out uint value)
    {
        value = 0;
        var shift = 0;
        while (pos < data.Length)
        {
            var b = data[pos++];
            if (shift == 28 && (b & 0xF0) != 0)
                return false;
            value |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return true;
            shift += 7;
            if (shift >= 35)
                return false;
        }

        return false;
    }

    private static bool TryReadSleb128(ReadOnlySpan<byte> data, ref int pos, out int value)
    {
        value = 0;
        var shift = 0;
        byte b;
        do
        {
            if (pos >= data.Length || shift >= 35)
                return false;
            b = data[pos++];
            if (shift == 28)
            {
                var validFifthByte = (b & 0x80) == 0 &&
                                     ((b & 0x08) == 0 ? (b & 0xF0) == 0 : (b & 0xF0) == 0x70);
                if (!validFifthByte)
                    return false;
            }
            value |= (b & 0x7F) << shift;
            shift += 7;
        }
        while ((b & 0x80) != 0);

        if (shift < 32 && (b & 0x40) != 0)
            value |= ~0 << shift;

        return true;
    }

    private static bool TrySkipSleb128_64(ReadOnlySpan<byte> data, ref int pos)
    {
        var shift = 0;
        while (pos < data.Length)
        {
            var b = data[pos++];
            if ((b & 0x80) == 0)
                return true;
            shift += 7;
            if (shift >= 70)
                return false;
        }

        return false;
    }

    private static bool TrySkipInitExpr(ReadOnlySpan<byte> data, ref int pos, out uint constI32)
    {
        constI32 = 0;
        while (pos < data.Length)
        {
            var opcode = data[pos++];
            switch (opcode)
            {
                case 0x0B: // end
                    return true;
                case 0x41: // i32.const
                    if (!TryReadSleb128(data, ref pos, out var i32Val))
                        return false;
                    constI32 = unchecked((uint)i32Val);
                    break;
                case 0x42: // i64.const
                    if (!TrySkipSleb128_64(data, ref pos))
                        return false;
                    break;
                case 0x43: // f32.const
                    if (pos + 4 > data.Length)
                        return false;
                    pos += 4;
                    break;
                case 0x44: // f64.const
                    if (pos + 8 > data.Length)
                        return false;
                    pos += 8;
                    break;
                case 0x23: // global.get
                case 0xD2: // ref.func
                    if (!TryReadUleb128(data, ref pos, out _))
                        return false;
                    break;
                case 0xD0: // ref.null
                    if (!TrySkipSleb128_64(data, ref pos))
                        return false;
                    break;
                case 0xD1: // ref.is_null
                case 0x6A: // i32.add
                case 0x6B: // i32.sub
                case 0x6C: // i32.mul
                case 0x7C: // i64.add
                case 0x7D: // i64.sub
                case 0x7E: // i64.mul
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    private static int GetUleb128Length(uint value)
    {
        var count = 0;
        do
        {
            value >>= 7;
            count++;
        }
        while (value != 0);
        return count;
    }

    private static void WriteUleb128(Stream output, uint value)
    {
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0)
                b |= 0x80;
            output.WriteByte(b);
        }
        while (value != 0);
    }

    private static void WriteSleb128(Stream output, int value)
    {
        var more = true;
        while (more)
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            var signBitSet = (b & 0x40) != 0;
            if ((value == 0 && !signBitSet) || (value == -1 && signBitSet))
                more = false;
            else
                b |= 0x80;
            output.WriteByte(b);
        }
    }
}
