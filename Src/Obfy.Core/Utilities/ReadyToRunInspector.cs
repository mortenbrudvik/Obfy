using System.Buffers.Binary;

namespace Obfy.Core.Utilities;

/// <summary>
/// Detects ReadyToRun (R2R) pre-compiled native code inside managed .NET PE assemblies
/// (<c>IMAGE_COR20_HEADER.ManagedNativeHeader</c> + <c>"RTR\0"</c> signature) and provides
/// deterministic R2R header stripping so obfuscated IL is never bypassed by stale pre-compiled R2R code.
/// </summary>
public static class ReadyToRunInspector
{
    public const uint ReadyToRunMagic = 0x00525452u; // "RTR\0"
    private const ushort Pe32Magic = 0x010B;
    private const ushort Pe32PlusMagic = 0x020B;

    /// <summary>
    /// Inspects raw PE bytes and returns <see langword="true"/> when the assembly carries a
    /// ReadyToRun <c>ManagedNativeHeader</c> directory with a valid <c>RTR\0</c> signature.
    /// </summary>
    public static bool IsReadyToRun(ReadOnlySpan<byte> peBytes) =>
        TryLocateManagedNativeHeader(peBytes, out _, out var magic) && magic == ReadyToRunMagic;

    /// <summary>
    /// Zeroes out the <c>ManagedNativeHeader</c> data directory in-place on a ReadyToRun PE image
    /// so CoreCLR falls back cleanly to JIT-compiling the obfuscated IL. Returns <see langword="true"/>
    /// if a ReadyToRun header was found and cleared.
    /// </summary>
    public static bool StripReadyToRunHeader(Span<byte> peBytes)
    {
        if (!TryLocateManagedNativeHeader(peBytes, out var dirEntryOffset, out var magic) || magic != ReadyToRunMagic)
            return false;

        // Clear ManagedNativeHeader RVA (4 bytes) and Size (4 bytes) inside IMAGE_COR20_HEADER.
        BinaryPrimitives.WriteUInt32LittleEndian(peBytes.Slice(dirEntryOffset, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(peBytes.Slice(dirEntryOffset + 4, 4), 0u);
        return true;
    }

    private static bool TryLocateManagedNativeHeader(
        ReadOnlySpan<byte> pe,
        out int cor20ManagedNativeDirOffset,
        out uint headerMagic)
    {
        cor20ManagedNativeDirOffset = 0;
        headerMagic = 0;

        if (pe.Length < 0x100 || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
            return false;

        var peOffset = BinaryPrimitives.ReadInt32LittleEndian(pe.Slice(0x3C, 4));
        if (peOffset < 0 || peOffset + 24 > pe.Length)
            return false;

        if (pe[peOffset] != (byte)'P' || pe[peOffset + 1] != (byte)'E' ||
            pe[peOffset + 2] != 0 || pe[peOffset + 3] != 0)
            return false;

        var numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.Slice(peOffset + 6, 2));
        var sizeOfOptionalHeader = BinaryPrimitives.ReadUInt16LittleEndian(pe.Slice(peOffset + 20, 2));
        var optOffset = peOffset + 24;
        var sectionsOffset = optOffset + sizeOfOptionalHeader;
        if (sectionsOffset + numberOfSections * 40 > pe.Length || sizeOfOptionalHeader < 112)
            return false;

        var optMagic = BinaryPrimitives.ReadUInt16LittleEndian(pe.Slice(optOffset, 2));
        var dataDirsOffset = optMagic switch
        {
            Pe32Magic => optOffset + 96,
            Pe32PlusMagic => optOffset + 112,
            _ => -1
        };
        if (dataDirsOffset < 0 || dataDirsOffset + 15 * 8 > pe.Length)
            return false;

        // DataDirectory[14] = IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR (COR20 header)
        var cor20Rva = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(dataDirsOffset + 14 * 8, 4));
        var cor20Size = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(dataDirsOffset + 14 * 8 + 4, 4));
        if (cor20Rva == 0 || cor20Size < 72)
            return false;

        if (!TryRvaToFileOffset(pe, sectionsOffset, numberOfSections, cor20Rva, out var cor20FileOffset) ||
            cor20FileOffset + 72 > pe.Length)
        {
            return false;
        }

        // IMAGE_COR20_HEADER.ManagedNativeHeader is at offset +64 (8 bytes: RVA + Size)
        cor20ManagedNativeDirOffset = cor20FileOffset + 64;
        var r2rRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(cor20ManagedNativeDirOffset, 4));
        var r2rSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(cor20ManagedNativeDirOffset + 4, 4));
        if (r2rRva == 0 || r2rSize < 4)
            return false;

        if (!TryRvaToFileOffset(pe, sectionsOffset, numberOfSections, r2rRva, out var r2rFileOffset) ||
            r2rFileOffset + 4 > pe.Length)
        {
            return false;
        }

        headerMagic = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(r2rFileOffset, 4));
        return true;
    }

    private static bool TryRvaToFileOffset(
        ReadOnlySpan<byte> pe,
        int sectionsOffset,
        int sectionCount,
        uint rva,
        out int fileOffset)
    {
        for (var i = 0; i < sectionCount; i++)
        {
            var sec = sectionsOffset + i * 40;
            var virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(sec + 8, 4));
            var virtualAddr = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(sec + 12, 4));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(sec + 16, 4));
            var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(sec + 20, 4));
            var span = Math.Max(virtualSize, rawSize);
            if (rva >= virtualAddr && rva < virtualAddr + span)
            {
                var delta = rva - virtualAddr;
                if (delta < rawSize)
                {
                    fileOffset = checked((int)(rawPtr + delta));
                    return true;
                }
            }
        }

        fileOffset = 0;
        return false;
    }
}
