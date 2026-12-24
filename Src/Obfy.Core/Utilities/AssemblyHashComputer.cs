using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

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

    /// <summary>
    /// 16-byte marker that precedes an integrity-bound bridge blob
    /// (<c>[16B BridgeMagic][32B ExpectedHash][32B MaskedSecret]</c>) in the PE image.
    /// </summary>
    public static readonly byte[] BridgeMagic = BuildBridgeMagic();

    public const int MagicSize = 16;
    public const int HashSize = 32;
    public const int BlobSize = MagicSize + HashSize;
    public const int BridgeSecretSize = 32;
    public const int BridgeSecretOffset = MagicSize + HashSize;
    public const int BridgeBlobSize = MagicSize + HashSize + BridgeSecretSize;

    private static byte[] BuildMagic() =>
        DecodeMagic(
            0x5A,
            17,
            [
                unchecked((byte)(0xA7 ^ (byte)(0x5A + 0 * 17))),
                unchecked((byte)(0x3C ^ (byte)(0x5A + 1 * 17))),
                unchecked((byte)(0x91 ^ (byte)(0x5A + 2 * 17))),
                unchecked((byte)(0xD4 ^ (byte)(0x5A + 3 * 17))),
                unchecked((byte)(0x5E ^ (byte)(0x5A + 4 * 17))),
                unchecked((byte)(0xB2 ^ (byte)(0x5A + 5 * 17))),
                unchecked((byte)(0x88 ^ (byte)(0x5A + 6 * 17))),
                unchecked((byte)(0xE2 ^ (byte)(0x5A + 7 * 17))),
                unchecked((byte)(0x9C ^ (byte)(0x5A + 8 * 17))),
                unchecked((byte)(0xA8 ^ (byte)(0x5A + 9 * 17))),
                unchecked((byte)(0x01 ^ (byte)(0x5A + 10 * 17))),
                unchecked((byte)(0xF3 ^ (byte)(0x5A + 11 * 17))),
                unchecked((byte)(0x6D ^ (byte)(0x5A + 12 * 17))),
                unchecked((byte)(0x4A ^ (byte)(0x5A + 13 * 17))),
                unchecked((byte)(0xC1 ^ (byte)(0x5A + 14 * 17))),
                unchecked((byte)(0x7B ^ (byte)(0x5A + 15 * 17)))
            ]);

    private static byte[] BuildBridgeMagic() =>
        DecodeMagic(
            0xA3,
            29,
            [
                unchecked((byte)(0xC9 ^ (byte)(0xA3 + 0 * 29))),
                unchecked((byte)(0x82 ^ (byte)(0xA3 + 1 * 29))),
                unchecked((byte)(0x4F ^ (byte)(0xA3 + 2 * 29))),
                unchecked((byte)(0xE5 ^ (byte)(0xA3 + 3 * 29))),
                unchecked((byte)(0x1B ^ (byte)(0xA3 + 4 * 29))),
                unchecked((byte)(0x97 ^ (byte)(0xA3 + 5 * 29))),
                unchecked((byte)(0xD0 ^ (byte)(0xA3 + 6 * 29))),
                unchecked((byte)(0x3A ^ (byte)(0xA3 + 7 * 29))),
                unchecked((byte)(0xF6 ^ (byte)(0xA3 + 8 * 29))),
                unchecked((byte)(0x64 ^ (byte)(0xA3 + 9 * 29))),
                unchecked((byte)(0xBD ^ (byte)(0xA3 + 10 * 29))),
                unchecked((byte)(0x28 ^ (byte)(0xA3 + 11 * 29))),
                unchecked((byte)(0x8E ^ (byte)(0xA3 + 12 * 29))),
                unchecked((byte)(0x53 ^ (byte)(0xA3 + 13 * 29))),
                unchecked((byte)(0xDA ^ (byte)(0xA3 + 14 * 29))),
                unchecked((byte)(0x91 ^ (byte)(0xA3 + 15 * 29)))
            ]);

    private static byte[] DecodeMagic(byte mask, byte step, ReadOnlySpan<byte> encoded)
    {
        var magic = new byte[encoded.Length];
        for (var i = 0; i < encoded.Length; i++)
            magic[i] = (byte)(encoded[i] ^ (byte)(mask + i * step));
        return magic;
    }

    /// <summary>
    /// Finds the unique anti-tamper integrity hash offset (32-byte slot) in <paramref name="fileBytes"/>.
    /// Checks static <see cref="Magic"/>/<see cref="BridgeMagic"/> markers first (throwing
    /// <see cref="InvalidOperationException"/> if a static marker occurs more than once), and falls back
    /// to <see cref="ModuleDefMD"/> metadata/RVA resolution when no static marker is present.
    /// </summary>
    public static int FindHashOffset(byte[] fileBytes) => FindHashOffset(fileBytes, out _);

    /// <summary>
    /// Finds the unique anti-tamper integrity hash offset (32-byte slot) in <paramref name="fileBytes"/>,
    /// setting <paramref name="hasBridge"/> when the 80-byte bridge blob is present.
    /// Checks static <see cref="Magic"/>/<see cref="BridgeMagic"/> markers first (throwing
    /// <see cref="InvalidOperationException"/> if a static marker occurs more than once), and falls back
    /// to <see cref="ModuleDefMD"/> metadata/RVA resolution when no static marker is present.
    /// </summary>
    public static int FindHashOffset(byte[] fileBytes, out bool hasBridge)
    {
        ArgumentNullException.ThrowIfNull(fileBytes);
        var staticOffset = TryFindStaticMagicOffset(fileBytes, out hasBridge);
        if (staticOffset >= 0)
            return staticOffset;

        return TryFindHashOffsetByMetadata(fileBytes, out hasBridge);
    }

    /// <summary>
    /// Locates the 32-byte anti-tamper hash slot in <paramref name="peBytes"/> by inspecting
    /// <see cref="ModuleDefMD"/> for the <c>HasFieldRVA</c> blob on an anti-tamper verifier type,
    /// falling back to <see cref="FindHashOffset(byte[])"/> for legacy/raw buffers.
    /// </summary>
    public static int FindHashOffsetByMetadata(byte[] peBytes) => FindHashOffsetByMetadata(peBytes, out _);

    /// <summary>
    /// Locates the 32-byte anti-tamper hash slot in <paramref name="peBytes"/> by inspecting
    /// <see cref="ModuleDefMD"/> for the <c>HasFieldRVA</c> blob on an anti-tamper verifier type,
    /// setting <paramref name="hasBridge"/> when the 80-byte bridge blob is present, and falling back
    /// to static marker search for legacy/raw buffers.
    /// </summary>
    public static int FindHashOffsetByMetadata(byte[] peBytes, out bool hasBridge)
    {
        ArgumentNullException.ThrowIfNull(peBytes);
        var metadataOffset = TryFindHashOffsetByMetadata(peBytes, out hasBridge);
        if (metadataOffset >= 0)
            return metadataOffset;

        return TryFindStaticMagicOffset(peBytes, out hasBridge);
    }

    private static int TryFindStaticMagicOffset(byte[] fileBytes, out bool hasBridge)
    {
        var magic = Magic;
        var bridgeMagic = BridgeMagic;
        var maxStandard = fileBytes.Length - BlobSize;
        var maxBridge = fileBytes.Length - BridgeBlobSize;
        var foundOffset = -1;
        hasBridge = false;

        for (var i = 0; i <= maxStandard; i++)
        {
            var window = fileBytes.AsSpan(i, magic.Length);
            var matchedStandard = window.SequenceEqual(magic);
            var matchedBridge = !matchedStandard && i <= maxBridge && window.SequenceEqual(bridgeMagic);
            if (!matchedStandard && !matchedBridge)
                continue;

            if (foundOffset >= 0)
            {
                throw new InvalidOperationException(
                    "Anti-tamper magic marker appeared more than once; cannot locate integrity hash unambiguously.");
            }

            foundOffset = i + magic.Length;
            hasBridge = matchedBridge;
        }

        return foundOffset;
    }

    private static int TryFindHashOffsetByMetadata(byte[] peBytes, out bool hasBridge)
    {
        hasBridge = false;
        if (peBytes.Length < 0x40 || peBytes[0] != (byte)'M' || peBytes[1] != (byte)'Z')
            return -1;

        if (!TryReadPeHeader(peBytes, out var numberOfSections, out _, out _, out var sectionStart, out _, out _))
            return -1;

        try
        {
            using var module = ModuleDefMD.Load(peBytes);
            FieldDef? foundField = null;
            var foundSize = 0;

            foreach (var type in module.GetTypes())
            {
                if (!IsAntiTamperVerifierType(type))
                    continue;

                if (!TryResolveBlobFieldOnType(type, out var candidateField, out var candidateSize) ||
                    candidateField is null)
                {
                    continue;
                }

                if (foundField is not null)
                    return -1;

                foundField = candidateField;
                foundSize = candidateSize;
            }

            if (foundField is null)
                return -1;

            if (!TryRvaToOffset(
                    peBytes,
                    (int)sectionStart,
                    numberOfSections,
                    (uint)foundField.RVA,
                    (uint)foundSize,
                    out var blobOffset))
            {
                return -1;
            }

            hasBridge = foundSize == BridgeBlobSize;
            return blobOffset + MagicSize;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidDataException or IOException)
        {
            return -1;
        }
    }

    internal static bool IsAntiTamperVerifierType(TypeDef type)
    {
        if (!type.IsAbstract || !type.IsSealed)
            return false;

        var typeName = type.Name?.String;
        if (!string.IsNullOrEmpty(typeName) &&
            typeName.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal))
        {
            return false;
        }

        var hasSha256 = false;
        var hasFailFastOrProcess = false;
        var hasLocationOrFileRead = false;

        foreach (var method in type.Methods)
        {
            if (!method.IsStatic || !method.HasBody || method.Body is null)
                continue;

            foreach (var instr in method.Body.Instructions)
            {
                if (instr.Operand is not IMethod called)
                    continue;

                var declName = called.DeclaringType?.FullName;
                var methodName = called.Name?.String;
                if (string.Equals(declName, "System.Security.Cryptography.SHA256", StringComparison.Ordinal))
                {
                    hasSha256 = true;
                }
                else if ((string.Equals(declName, "System.Environment", StringComparison.Ordinal) &&
                          string.Equals(methodName, "FailFast", StringComparison.Ordinal)) ||
                         (string.Equals(declName, "System.Diagnostics.Process", StringComparison.Ordinal) &&
                          string.Equals(methodName, "GetCurrentProcess", StringComparison.Ordinal)))
                {
                    hasFailFastOrProcess = true;
                }
                else if ((string.Equals(declName, "System.Reflection.Assembly", StringComparison.Ordinal) &&
                          string.Equals(methodName, "get_Location", StringComparison.Ordinal)) ||
                         (string.Equals(declName, "System.IO.File", StringComparison.Ordinal) &&
                          string.Equals(methodName, "ReadAllBytes", StringComparison.Ordinal)))
                {
                    hasLocationOrFileRead = true;
                }
            }
        }

        return hasSha256 && hasFailFastOrProcess && hasLocationOrFileRead;
    }

    internal static bool TryResolveBlobFieldOnType(TypeDef type, out FieldDef? blobField, out int blobSize)
    {
        blobField = null;
        blobSize = 0;

        var ilBlobFields = new HashSet<FieldDef>();
        var hostBlobFields = new HashSet<FieldDef>();
        foreach (var method in type.Methods)
        {
            if (!method.IsStatic || !method.HasBody || method.Body is null)
                continue;

            var callsGetIl = false;
            var callsAppContextGetData = false;
            foreach (var instr in method.Body.Instructions)
            {
                if (instr.Operand is not IMethod called)
                    continue;

                if (string.Equals(called.Name?.String, "GetILAsByteArray", StringComparison.Ordinal))
                {
                    callsGetIl = true;
                }
                else if (string.Equals(called.Name?.String, "GetData", StringComparison.Ordinal) &&
                         string.Equals(called.DeclaringType?.FullName, "System.AppContext", StringComparison.Ordinal))
                {
                    callsAppContextGetData = true;
                }

                if (callsGetIl && callsAppContextGetData)
                    break;
            }

            if (!callsGetIl && !callsAppContextGetData)
                continue;

            foreach (var instr in method.Body.Instructions)
            {
                if (instr.OpCode.Code == Code.Ldtoken && instr.Operand is FieldDef f)
                {
                    if (callsGetIl)
                        ilBlobFields.Add(f);
                    if (callsAppContextGetData)
                        hostBlobFields.Add(f);
                }
            }
        }

        FieldDef? candidate = null;
        var candidateSize = 0;
        var candidateCount = 0;

        foreach (var field in type.Fields)
        {
            if (!field.IsStatic || !field.HasFieldRVA || field.RVA == 0)
                continue;
            if (ilBlobFields.Contains(field) || hostBlobFields.Contains(field))
                continue;
            if (string.Equals(field.Name?.String, "_ilBlob", StringComparison.Ordinal) ||
                string.Equals(field.Name?.String, "_hostBlob", StringComparison.Ordinal))
                continue;

            var size = GetRvaBlobSize(field);
            if (size is not (BlobSize or BridgeBlobSize))
                continue;

            if (string.Equals(field.Name?.String, "_blob", StringComparison.Ordinal))
            {
                blobField = field;
                blobSize = size;
                return true;
            }

            candidate = field;
            candidateSize = size;
            candidateCount++;
        }

        if (candidateCount == 1 && candidate is not null)
        {
            blobField = candidate;
            blobSize = candidateSize;
            return true;
        }

        return false;
    }

    internal static int GetRvaBlobSize(FieldDef field)
    {
        if (field.InitialValue is { Length: > 0 } init)
            return init.Length;

        var typeDef = field.FieldSig?.Type?.RemovePinnedAndModifiers()?.TryGetTypeDef();
        if (typeDef?.ClassLayout is { } layout && layout.ClassSize > 0)
            return (int)layout.ClassSize;

        return 0;
    }

    /// <summary>
    /// SHA-256 of <paramref name="fileBytes"/> with the hash slot, strong-name signature,
    /// PE CheckSum, Authenticode DataDirectory[4], and any trailing Authenticode signature excluded.
    /// </summary>
    public static byte[] ComputeIntegrityHash(byte[] fileBytes, int hashOffset) =>
        ComputeIntegrityHash(fileBytes, hashOffset, hasBridge: false);

    /// <summary>
    /// SHA-256 of <paramref name="fileBytes"/> with the hash (and optional 32-byte bridge secret) slot,
    /// strong-name signature, PE CheckSum, Authenticode DataDirectory[4], and trailing Authenticode
    /// signature excluded.
    /// </summary>
    public static byte[] ComputeIntegrityHash(byte[] fileBytes, int hashOffset, bool hasBridge)
    {
        var copy = (byte[])fileBytes.Clone();
        var slotSize = hasBridge ? HashSize + BridgeSecretSize : HashSize;
        Array.Clear(copy, hashOffset, slotSize);
        ZeroStrongNameSignature(copy);
        var hashLength = ZeroAuthenticodeAndCheckSum(copy, hashOffset, hasBridge);
        return SHA256.HashData(copy.AsSpan(0, hashLength));
    }

    /// <summary>
    /// Locates the magic blob, hashes the file with the hash slot (and optional bridge secret) and
    /// strong-name signature blob zeroed, writes the digest into the slot, and masks the bridge secret
    /// with the computed digest when present.
    /// </summary>
    public static void PatchIntegrityHash(string assemblyPath)
    {
        var bytes = File.ReadAllBytes(assemblyPath);
        var hashOffset = FindHashOffsetByMetadata(bytes, out var hasBridge);
        if (hashOffset < 0)
            throw new InvalidOperationException("Anti-tamper magic blob was not found; cannot patch integrity hash.");

        var hash = ComputeIntegrityHash(bytes, hashOffset, hasBridge);
        Buffer.BlockCopy(hash, 0, bytes, hashOffset, HashSize);
        if (hasBridge)
        {
            for (var i = 0; i < BridgeSecretSize; i++)
                bytes[hashOffset + HashSize + i] ^= hash[i];
        }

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
    public static int ZeroAuthenticodeAndCheckSum(byte[] pe, int hashOffset = -1, bool hasBridge = false)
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

            var slotSize = hasBridge ? HashSize + BridgeSecretSize : HashSize;
            if (certOffset >= minCertOffset &&
                (hashOffset < 0 || certOffset >= (long)hashOffset + slotSize) &&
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
