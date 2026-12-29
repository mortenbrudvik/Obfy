using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Obfy.Core.Utilities;

/// <summary>
/// Entry in the XBF v2 <c>AssemblyTable</c>.
/// </summary>
public sealed class XbfAssemblyEntry
{
    public uint ProviderKind { get; set; }
    public uint StringId { get; set; }
}

/// <summary>
/// Entry in the XBF v2 <c>TypeNamespaceTable</c>.
/// </summary>
public sealed class XbfTypeNamespaceEntry
{
    public uint AssemblyId { get; set; }
    public uint StringId { get; set; }
}

/// <summary>
/// Entry in the XBF v2 <c>TypeTable</c>.
/// </summary>
public sealed class XbfTypeEntry
{
    public uint Flags { get; set; }
    public uint TypeNamespaceId { get; set; }
    public uint StringId { get; set; }
}

/// <summary>
/// Entry in the XBF v2 <c>PropertyTable</c>.
/// </summary>
public sealed class XbfPropertyEntry
{
    public uint Flags { get; set; }
    public uint TypeId { get; set; }
    public uint StringId { get; set; }
}

/// <summary>
/// Entry in the XBF v2 <c>XmlNamespaceTable</c>.
/// </summary>
public sealed class XbfXmlNamespaceEntry
{
    public uint StringId { get; set; }
}

/// <summary>
/// Spec-accurate parser, inspector, and rewriter for WinUI / UWP XBF v2 (<c>XBF\0</c>, major version 2)
/// binary XAML files, supporting both v2.0 (68-byte header) and v2.1 (132-byte header with 64-byte hash
/// and null-terminated UTF-16LE strings) as well as <c>GenXbf.dll</c> post-prefix metadata sizing.
/// </summary>
public sealed class XbfDocument
{
    public const uint ExpectedMajorVersion = 2;
    public const int PrefixSize = 12;
    public const int HeaderSizeWithoutHash = 68;
    public const int HeaderSizeWithHash = 132;
    public const int HashByteLength = 64;

    private const uint MaxTableEntries = 1_000_000;
    private const string UsingPrefix = "using:";
    private const string ClrNamespacePrefix = "clr-namespace:";

    private bool _hashDirty;

    public uint MajorFileVersion { get; set; } = ExpectedMajorVersion;
    public uint MinorFileVersion { get; set; } = 1;
    public bool HasHash { get; set; } = true;
    public byte[] HashBytes { get; set; } = new byte[HashByteLength];
    public bool StringsNullTerminated { get; set; } = true;
    public bool MetadataSizeIncludesHeader { get; set; }

    /// <summary>
    /// Base file offset from which header table offsets are measured:
    /// <c>HeaderSize</c> (table offsets relative to end of header, i.e. <c>StringTableOffset == 0</c>),
    /// <c>0</c> (absolute from start of file), or <c>12</c> (relative to end of 12-byte prefix, as emitted by <c>GenXbf.dll</c>).
    /// </summary>
    public int TableOffsetBase { get; set; } = HeaderSizeWithHash;

    public int HeaderSize => HasHash ? HeaderSizeWithHash : HeaderSizeWithoutHash;

    public List<string> Strings { get; } = [];
    public List<XbfAssemblyEntry> Assemblies { get; } = [];
    public List<XbfTypeNamespaceEntry> TypeNamespaces { get; } = [];
    public List<XbfTypeEntry> Types { get; } = [];
    public List<XbfPropertyEntry> Properties { get; } = [];
    public List<XbfXmlNamespaceEntry> XmlNamespaces { get; } = [];
    public byte[] NodeSection { get; set; } = [];

    /// <summary>
    /// Fast magic and version check for XBF v2 payloads (<c>"XBF\0"</c> and <c>MajorFileVersion == 2</c>).
    /// </summary>
    public static bool IsXbfV2(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSizeWithoutHash &&
        data[0] == (byte)'X' &&
        data[1] == (byte)'B' &&
        data[2] == (byte)'F' &&
        data[3] == 0x00 &&
        BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4)) == ExpectedMajorVersion;

    public static bool TryParse(byte[]? data, out XbfDocument? document)
    {
        if (data is null)
        {
            document = null;
            return false;
        }

        return TryParse(data.AsSpan(), out document);
    }

    /// <summary>
    /// Parses an XBF v2 binary payload with strict bounds validation.
    /// Fails closed (returns <see langword="false"/> and never throws) on malformed, truncated, or non-v2 inputs.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out XbfDocument? document)
    {
        document = null;

        if (!IsXbfV2(data))
            return false;

        var metadataSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        var nodeSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        var majorVersion = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        var minorVersion = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));

        if (majorVersion != ExpectedMajorVersion || minorVersion > 1)
            return false;

        var rawStringOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(20, 8));
        var rawAssemblyOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(28, 8));
        var rawTypeNsOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(36, 8));
        var rawTypeOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(44, 8));
        var rawPropertyOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(52, 8));
        var rawXmlNsOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(60, 8));

        if (!TryDetectLayout(
                data.Length,
                metadataSize,
                nodeSize,
                minorVersion,
                rawStringOffset,
                out var hasHash,
                out var headerSize,
                out var metadataSizeIncludesHeader,
                out var offsetBase,
                out var metadataEnd))
        {
            return false;
        }

        if (!TryResolveTableOffset(rawStringOffset, offsetBase, headerSize, metadataEnd, out var stringAbs) ||
            stringAbs != headerSize ||
            !TryResolveTableOffset(rawAssemblyOffset, offsetBase, stringAbs, metadataEnd, out var assemblyAbs) ||
            !TryResolveTableOffset(rawTypeNsOffset, offsetBase, assemblyAbs, metadataEnd, out var typeNsAbs) ||
            !TryResolveTableOffset(rawTypeOffset, offsetBase, typeNsAbs, metadataEnd, out var typeAbs) ||
            !TryResolveTableOffset(rawPropertyOffset, offsetBase, typeAbs, metadataEnd, out var propertyAbs) ||
            !TryResolveTableOffset(rawXmlNsOffset, offsetBase, propertyAbs, metadataEnd, out var xmlNsAbs))
        {
            return false;
        }

        if (!TryParseStringTable(
                data.Slice(stringAbs, assemblyAbs - stringAbs),
                minorVersion,
                out var strings,
                out var stringsNullTerminated))
        {
            return false;
        }

        if (!TryParseAssemblyTable(
                data.Slice(assemblyAbs, typeNsAbs - assemblyAbs),
                strings.Count,
                out var assemblies))
        {
            return false;
        }

        if (!TryParseTypeNamespaceTable(
                data.Slice(typeNsAbs, typeAbs - typeNsAbs),
                assemblies.Count,
                strings.Count,
                out var typeNamespaces))
        {
            return false;
        }

        if (!TryParseTypeTable(
                data.Slice(typeAbs, propertyAbs - typeAbs),
                typeNamespaces.Count,
                strings.Count,
                out var types))
        {
            return false;
        }

        if (!TryParsePropertyTable(
                data.Slice(propertyAbs, xmlNsAbs - propertyAbs),
                types.Count,
                strings.Count,
                out var properties))
        {
            return false;
        }

        if (!TryParseXmlNamespaceTable(
                data.Slice(xmlNsAbs, metadataEnd - xmlNsAbs),
                strings.Count,
                out var xmlNamespaces))
        {
            return false;
        }

        var doc = new XbfDocument
        {
            MajorFileVersion = majorVersion,
            MinorFileVersion = minorVersion,
            HasHash = hasHash,
            HashBytes = hasHash ? data.Slice(HeaderSizeWithoutHash, HashByteLength).ToArray() : [],
            StringsNullTerminated = stringsNullTerminated,
            MetadataSizeIncludesHeader = metadataSizeIncludesHeader,
            TableOffsetBase = offsetBase,
            NodeSection = data.Slice(metadataEnd, checked((int)nodeSize)).ToArray()
        };

        doc.Strings.AddRange(strings);
        doc.Assemblies.AddRange(assemblies);
        doc.TypeNamespaces.AddRange(typeNamespaces);
        doc.Types.AddRange(types);
        doc.Properties.AddRange(properties);
        doc.XmlNamespaces.AddRange(xmlNamespaces);

        document = doc;
        return true;
    }

    /// <summary>
    /// Serializes this XBF v2 document back to binary format, recomputing <c>MetadataSize</c>,
    /// all 6 metadata table offsets, and (when modified and a 64-byte hash header is present)
    /// the UTF-16LE hex SHA-256 header hash while preserving the node section verbatim.
    /// </summary>
    public byte[] Serialize()
    {
        var headerSize = HeaderSize;
        var metadataTables = SerializeMetadataTables(
            out var stringRel,
            out var assemblyRel,
            out var typeNsRel,
            out var typeRel,
            out var propertyRel,
            out var xmlNsRel);

        var nodeSection = NodeSection ?? [];
        var metadataSize = checked((uint)(MetadataSizeIncludesHeader
            ? (headerSize - PrefixSize) + metadataTables.Length
            : metadataTables.Length));
        var nodeSize = checked((uint)nodeSection.Length);

        byte[]? hashToWrite = null;
        if (HasHash)
        {
            if (_hashDirty)
            {
                hashToWrite = ComputeUtf16HexHash(metadataTables, nodeSection);
                HashBytes = hashToWrite;
                _hashDirty = false;
            }
            else
            {
                hashToWrite = new byte[HashByteLength];
                if (HashBytes is { Length: > 0 })
                    Buffer.BlockCopy(HashBytes, 0, hashToWrite, 0, Math.Min(HashBytes.Length, HashByteLength));
            }
        }

        var output = new byte[checked(headerSize + metadataTables.Length + nodeSection.Length)];
        var span = output.AsSpan();

        span[0] = (byte)'X';
        span[1] = (byte)'B';
        span[2] = (byte)'F';
        span[3] = 0x00;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), metadataSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), nodeSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), MajorFileVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), MinorFileVersion);

        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(20, 8), ComputeHeaderOffset(headerSize, stringRel, TableOffsetBase));
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(28, 8), ComputeHeaderOffset(headerSize, assemblyRel, TableOffsetBase));
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(36, 8), ComputeHeaderOffset(headerSize, typeNsRel, TableOffsetBase));
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(44, 8), ComputeHeaderOffset(headerSize, typeRel, TableOffsetBase));
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(52, 8), ComputeHeaderOffset(headerSize, propertyRel, TableOffsetBase));
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(60, 8), ComputeHeaderOffset(headerSize, xmlNsRel, TableOffsetBase));

        if (HasHash && hashToWrite is not null)
            hashToWrite.CopyTo(span.Slice(HeaderSizeWithoutHash, HashByteLength));

        metadataTables.CopyTo(span.Slice(headerSize));
        nodeSection.CopyTo(span.Slice(headerSize + metadataTables.Length));

        return output;
    }

    public string GetString(uint stringId) =>
        stringId < (uint)Strings.Count ? Strings[(int)stringId] : string.Empty;

    public string GetAssemblyName(uint assemblyId) =>
        assemblyId < (uint)Assemblies.Count ? GetString(Assemblies[(int)assemblyId].StringId) : string.Empty;

    public string GetTypeNamespaceName(uint typeNamespaceId) =>
        typeNamespaceId < (uint)TypeNamespaces.Count ? GetString(TypeNamespaces[(int)typeNamespaceId].StringId) : string.Empty;

    public string GetTypeShortName(uint typeId) =>
        typeId < (uint)Types.Count ? GetString(Types[(int)typeId].StringId) : string.Empty;

    public string GetTypeFullName(uint typeId)
    {
        if (typeId >= (uint)Types.Count)
            return string.Empty;

        var type = Types[(int)typeId];
        var shortName = GetString(type.StringId).Trim();
        if (shortName.Length == 0)
            return string.Empty;

        var ns = GetTypeNamespaceName(type.TypeNamespaceId).Trim();
        return ns.Length == 0 ? shortName : $"{ns}.{shortName}";
    }

    public string GetPropertyName(uint propertyId) =>
        propertyId < (uint)Properties.Count ? GetString(Properties[(int)propertyId].StringId) : string.Empty;

    public string GetXmlNamespace(uint xmlNamespaceId) =>
        xmlNamespaceId < (uint)XmlNamespaces.Count ? GetString(XmlNamespaces[(int)xmlNamespaceId].StringId) : string.Empty;

    /// <summary>
    /// Extracts all distinct <c>(AssemblySimpleName, FullTypeName)</c> pairs referenced by this document's
    /// <c>TypeTable</c>, <c>TypeNamespaceTable</c>, and <c>AssemblyTable</c>.
    /// </summary>
    public IReadOnlyList<(string AssemblySimpleName, string FullTypeName)> ExtractReferencedTypes()
    {
        var seen = new HashSet<(string, string)>();
        var result = new List<(string AssemblySimpleName, string FullTypeName)>();

        for (var i = 0; i < Types.Count; i++)
        {
            var type = Types[i];
            var shortName = GetString(type.StringId).Trim();
            if (shortName.Length == 0)
                continue;

            var nsEntry = type.TypeNamespaceId < (uint)TypeNamespaces.Count
                ? TypeNamespaces[(int)type.TypeNamespaceId]
                : null;
            var nsName = nsEntry is not null ? GetString(nsEntry.StringId).Trim() : string.Empty;
            var asmName = nsEntry is not null
                ? NormalizeAssemblySimpleName(GetAssemblyName(nsEntry.AssemblyId))
                : string.Empty;

            var fullTypeName = nsName.Length == 0 ? shortName : $"{nsName}.{shortName}";
            var pair = (asmName, fullTypeName);
            if (seen.Add(pair))
                result.Add(pair);
        }

        return result;
    }

    public static IReadOnlyList<(string AssemblySimpleName, string FullTypeName)> ExtractReferencedTypes(byte[] xbfBytes)
    {
        if (xbfBytes is null)
            return [];

        return ExtractReferencedTypes(xbfBytes.AsSpan());
    }

    public static IReadOnlyList<(string AssemblySimpleName, string FullTypeName)> ExtractReferencedTypes(ReadOnlySpan<byte> xbfBytes)
    {
        if (!TryParse(xbfBytes, out var doc) || doc is null)
            return [];

        return doc.ExtractReferencedTypes();
    }

    public static bool TryRewrite(
        byte[] data,
        string currentAssemblySimpleName,
        XamlRenameMap renameMap,
        out byte[] rewrittenBytes,
        out int rewriteCount)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(renameMap);

        if (!TryParse(data.AsSpan(), out var doc) || doc is null)
        {
            rewrittenBytes = data;
            rewriteCount = 0;
            return false;
        }

        rewriteCount = doc.Rewrite(currentAssemblySimpleName, renameMap);
        rewrittenBytes = rewriteCount > 0 ? doc.Serialize() : data;
        return true;
    }

    public static bool TryRewrite(
        ReadOnlySpan<byte> data,
        string currentAssemblySimpleName,
        XamlRenameMap renameMap,
        out byte[] rewrittenBytes,
        out int rewriteCount)
    {
        ArgumentNullException.ThrowIfNull(renameMap);

        if (!TryParse(data, out var doc) || doc is null)
        {
            rewrittenBytes = data.ToArray();
            rewriteCount = 0;
            return false;
        }

        rewriteCount = doc.Rewrite(currentAssemblySimpleName, renameMap);
        rewrittenBytes = rewriteCount > 0 ? doc.Serialize() : data.ToArray();
        return true;
    }

    /// <summary>
    /// Rewrites <c>TypeTable</c>, <c>TypeNamespaceTable</c>, <c>PropertyTable</c>, and
    /// <c>XmlNamespaceTable</c> entries in-place according to <paramref name="renameMap"/>.
    /// Original <c>StringTable</c> slots are never mutated in place: rewritten strings are
    /// always appended to <c>StringTable</c> so aliased metadata entries and opaque node-stream
    /// string references remain completely intact.
    /// </summary>
    public int Rewrite(string currentAssemblySimpleName, XamlRenameMap renameMap)
    {
        ArgumentNullException.ThrowIfNull(renameMap);
        currentAssemblySimpleName ??= string.Empty;

        // Snapshot all original resolved metadata before making any edits so cross-table
        // lookups (e.g. PropertyTable -> TypeTable -> TypeNamespaceTable -> AssemblyTable)
        // always use original names.
        var origStrings = Strings.ToArray();
        var origAssemblies = new string[Assemblies.Count];
        for (var i = 0; i < Assemblies.Count; i++)
            origAssemblies[i] = NormalizeAssemblySimpleName(origStrings[Assemblies[i].StringId]);

        var origNamespaces = new (uint AssemblyId, string Asm, string NamespaceName)[TypeNamespaces.Count];
        for (var i = 0; i < TypeNamespaces.Count; i++)
        {
            var entry = TypeNamespaces[i];
            origNamespaces[i] = (entry.AssemblyId, origAssemblies[entry.AssemblyId], origStrings[entry.StringId]);
        }

        var origTypes = new (uint TypeNamespaceId, string Asm, string OldNs, string OldShortName, string OldFullName)[Types.Count];
        for (var i = 0; i < Types.Count; i++)
        {
            var entry = Types[i];
            var nsInfo = origNamespaces[entry.TypeNamespaceId];
            var oldShortName = origStrings[entry.StringId];
            var oldFullName = string.IsNullOrEmpty(oldShortName)
                ? string.Empty
                : (string.IsNullOrEmpty(nsInfo.NamespaceName) ? oldShortName : $"{nsInfo.NamespaceName}.{oldShortName}");
            origTypes[i] = (entry.TypeNamespaceId, nsInfo.Asm, nsInfo.NamespaceName, oldShortName, oldFullName);
        }

        // Append-only string allocator: never mutates original indices [0..origStrings.Length-1],
        // guaranteeing zero corruption of shared StringIds across tables or in NodeSection.
        var appendedStringIds = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint AllocateString(string value)
        {
            if (appendedStringIds.TryGetValue(value, out var existingId))
                return existingId;

            var newId = checked((uint)Strings.Count);
            Strings.Add(value);
            appendedStringIds[value] = newId;
            return newId;
        }

        // Compute target namespaces for each TypeTable entry first so we know whether a
        // TypeNamespaceTable slot can be updated uniformly or needs a cloned entry.
        var typeTargetNewFullNames = new string?[Types.Count];
        var typeTargetNewNamespaces = new string?[Types.Count];
        var typeTargetNewShortNames = new string?[Types.Count];
        var nsEntryTargetNamespaces = new Dictionary<uint, HashSet<string>>();

        for (var i = 0; i < Types.Count; i++)
        {
            var orig = origTypes[i];
            if (string.IsNullOrEmpty(orig.OldShortName))
                continue;

            var resolvedNs = orig.OldNs;
            if (renameMap.TryResolveType(orig.Asm, currentAssemblySimpleName, orig.OldFullName, out var newFullName) &&
                !string.Equals(newFullName, orig.OldFullName, StringComparison.Ordinal))
            {
                SplitRuntimeFullName(newFullName, out var newNs, out var newShortName);
                typeTargetNewFullNames[i] = newFullName;
                typeTargetNewNamespaces[i] = newNs;
                typeTargetNewShortNames[i] = newShortName;
                resolvedNs = newNs;
            }
            else if (TryResolveNamespaceWithFallback(renameMap, orig.Asm, currentAssemblySimpleName, orig.OldNs, out var mappedNs))
            {
                resolvedNs = mappedNs;
            }

            if (!nsEntryTargetNamespaces.TryGetValue(orig.TypeNamespaceId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                nsEntryTargetNamespaces[orig.TypeNamespaceId] = set;
            }
            set.Add(resolvedNs);
        }

        var rewriteCount = 0;
        var updatedNamespaceSlots = new HashSet<uint>();
        var appendedNamespaceIds = new Dictionary<(uint AssemblyId, string NamespaceName), uint>();

        uint GetOrCreateNamespaceEntry(uint assemblyId, string newNamespace)
        {
            var key = (assemblyId, newNamespace);
            if (appendedNamespaceIds.TryGetValue(key, out var existingNsId))
                return existingNsId;

            var newNsId = checked((uint)TypeNamespaces.Count);
            TypeNamespaces.Add(new XbfTypeNamespaceEntry
            {
                AssemblyId = assemblyId,
                StringId = AllocateString(newNamespace)
            });
            appendedNamespaceIds[key] = newNsId;
            return newNsId;
        }

        // 1. Rewrite TypeTable entries (short type names and moved namespaces).
        for (var i = 0; i < Types.Count; i++)
        {
            var newFullName = typeTargetNewFullNames[i];
            if (newFullName is null)
                continue;

            var orig = origTypes[i];
            var newShortName = typeTargetNewShortNames[i]!;
            var newNs = typeTargetNewNamespaces[i]!;

            if (!string.Equals(newShortName, orig.OldShortName, StringComparison.Ordinal))
            {
                Types[i].StringId = AllocateString(newShortName);
                rewriteCount++;
            }

            if (!string.Equals(newNs, orig.OldNs, StringComparison.Ordinal))
            {
                var origNsId = orig.TypeNamespaceId;
                var targetsForSlot = nsEntryTargetNamespaces[origNsId];
                if (targetsForSlot.Count == 1)
                {
                    // Every type sharing origNsId moves to the exact same newNs -> update slot once.
                    if (updatedNamespaceSlots.Add(origNsId))
                    {
                        TypeNamespaces[(int)origNsId].StringId = AllocateString(newNs);
                        rewriteCount++;
                    }
                }
                else
                {
                    // Shared namespace slot has types staying in different namespaces -> clone slot.
                    Types[i].TypeNamespaceId = GetOrCreateNamespaceEntry(origNamespaces[origNsId].AssemblyId, newNs);
                    rewriteCount++;
                }
            }
        }

        // 2. Rewrite remaining TypeNamespaceTable entries via NamespaceRenames.
        for (var i = 0; i < origNamespaces.Length; i++)
        {
            var nsId = (uint)i;
            if (updatedNamespaceSlots.Contains(nsId))
                continue;

            var origNs = origNamespaces[i];
            if (string.IsNullOrEmpty(origNs.NamespaceName))
                continue;

            // If types sharing this namespace slot diverged (some kept oldNs), do not mutate the shared slot.
            if (nsEntryTargetNamespaces.TryGetValue(nsId, out var slotTargets) &&
                slotTargets.Count > 1 &&
                slotTargets.Contains(origNs.NamespaceName))
            {
                continue;
            }

            if (TryResolveNamespaceWithFallback(renameMap, origNs.Asm, currentAssemblySimpleName, origNs.NamespaceName, out var newNs) &&
                !string.Equals(newNs, origNs.NamespaceName, StringComparison.Ordinal))
            {
                TypeNamespaces[i].StringId = AllocateString(newNs);
                updatedNamespaceSlots.Add(nsId);
                rewriteCount++;
            }
        }

        // 3. Rewrite PropertyTable entries (properties, attached properties, events, fields).
        for (var i = 0; i < Properties.Count; i++)
        {
            var prop = Properties[i];
            var oldPropName = origStrings[prop.StringId];
            if (string.IsNullOrEmpty(oldPropName))
                continue;

            var owner = origTypes[prop.TypeId];
            if (string.IsNullOrEmpty(owner.OldFullName))
                continue;

            var ownerAsm = ResolveEffectiveAssembly(owner.Asm, currentAssemblySimpleName);
            if (TryResolveMember(renameMap, ownerAsm, currentAssemblySimpleName, owner.OldFullName, oldPropName, out var newPropName) &&
                !string.Equals(newPropName, oldPropName, StringComparison.Ordinal))
            {
                prop.StringId = AllocateString(newPropName);
                rewriteCount++;
            }
        }

        // 4. Rewrite XmlNamespaceTable entries (`using:<Namespace>` and `clr-namespace:<Namespace>[;assembly=<Asm>]`).
        for (var i = 0; i < XmlNamespaces.Count; i++)
        {
            var entry = XmlNamespaces[i];
            var oldXmlNs = origStrings[entry.StringId];
            if (string.IsNullOrEmpty(oldXmlNs))
                continue;

            if (TryRewriteXmlNamespace(oldXmlNs, currentAssemblySimpleName, renameMap, out var newXmlNs) &&
                !string.Equals(newXmlNs, oldXmlNs, StringComparison.Ordinal))
            {
                entry.StringId = AllocateString(newXmlNs);
                rewriteCount++;
            }
        }

        if (rewriteCount > 0 && HasHash)
            _hashDirty = true;

        return rewriteCount;
    }

    private byte[] SerializeMetadataTables(
        out int stringRel,
        out int assemblyRel,
        out int typeNsRel,
        out int typeRel,
        out int propertyRel,
        out int xmlNsRel)
    {
        using var ms = new MemoryStream();

        stringRel = checked((int)ms.Position);
        WriteUInt32(ms, checked((uint)Strings.Count));
        foreach (var raw in Strings)
        {
            var str = raw ?? string.Empty;
            WriteUInt32(ms, checked((uint)str.Length));
            if (str.Length > 0)
            {
                var bytes = Encoding.Unicode.GetBytes(str);
                ms.Write(bytes, 0, bytes.Length);
            }
            if (StringsNullTerminated)
            {
                ms.WriteByte(0);
                ms.WriteByte(0);
            }
        }

        assemblyRel = checked((int)ms.Position);
        WriteUInt32(ms, checked((uint)Assemblies.Count));
        foreach (var asm in Assemblies)
        {
            WriteUInt32(ms, asm.ProviderKind);
            WriteUInt32(ms, asm.StringId);
        }

        typeNsRel = checked((int)ms.Position);
        WriteUInt32(ms, checked((uint)TypeNamespaces.Count));
        foreach (var ns in TypeNamespaces)
        {
            WriteUInt32(ms, ns.AssemblyId);
            WriteUInt32(ms, ns.StringId);
        }

        typeRel = checked((int)ms.Position);
        WriteUInt32(ms, checked((uint)Types.Count));
        foreach (var type in Types)
        {
            WriteUInt32(ms, type.Flags);
            WriteUInt32(ms, type.TypeNamespaceId);
            WriteUInt32(ms, type.StringId);
        }

        propertyRel = checked((int)ms.Position);
        WriteUInt32(ms, checked((uint)Properties.Count));
        foreach (var prop in Properties)
        {
            WriteUInt32(ms, prop.Flags);
            WriteUInt32(ms, prop.TypeId);
            WriteUInt32(ms, prop.StringId);
        }

        xmlNsRel = checked((int)ms.Position);
        WriteUInt32(ms, checked((uint)XmlNamespaces.Count));
        foreach (var xmlNs in XmlNamespaces)
        {
            WriteUInt32(ms, xmlNs.StringId);
        }

        return ms.ToArray();
    }

    private static ulong ComputeHeaderOffset(int headerSize, int tableRelativeOffset, int offsetBase)
    {
        var absOffset = checked((long)headerSize + tableRelativeOffset);
        var encoded = absOffset - offsetBase;
        if (encoded < 0)
            throw new InvalidOperationException($"Invalid XBF TableOffsetBase ({offsetBase}) for header size ({headerSize}).");
        return (ulong)encoded;
    }

    private static byte[] ComputeUtf16HexHash(byte[] metadataTables, byte[] nodeSection)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(metadataTables);
        hasher.AppendData(nodeSection);
        var digest = hasher.GetHashAndReset();
        // 16 bytes -> 32 uppercase hex chars -> 64 UTF-16LE bytes (char16[32]).
        var hex32 = Convert.ToHexString(digest.AsSpan(0, 16));
        return Encoding.Unicode.GetBytes(hex32);
    }

    private static bool TryDetectLayout(
        int totalLength,
        uint metadataSize,
        uint nodeSize,
        uint minorVersion,
        ulong rawStringOffset,
        out bool hasHash,
        out int headerSize,
        out bool metadataSizeIncludesHeader,
        out int offsetBase,
        out int metadataEnd)
    {
        hasHash = false;
        headerSize = 0;
        metadataSizeIncludesHeader = false;
        offsetBase = 0;
        metadataEnd = 0;

        var totalUlong = (ulong)totalLength;

        // Layout 1: 132-byte header (with 64-byte hash), MetadataSize = tables only.
        if (totalLength >= HeaderSizeWithHash &&
            (ulong)HeaderSizeWithHash + metadataSize + nodeSize == totalUlong)
        {
            hasHash = true;
            headerSize = HeaderSizeWithHash;
            metadataSizeIncludesHeader = false;
            metadataEnd = checked(HeaderSizeWithHash + (int)metadataSize);
            return TryDetermineOffsetBase(rawStringOffset, headerSize, out offsetBase);
        }

        // Layout 2: 68-byte header (no hash), MetadataSize = tables only.
        if (totalLength >= HeaderSizeWithoutHash &&
            (ulong)HeaderSizeWithoutHash + metadataSize + nodeSize == totalUlong)
        {
            hasHash = false;
            headerSize = HeaderSizeWithoutHash;
            metadataSizeIncludesHeader = false;
            metadataEnd = checked(HeaderSizeWithoutHash + (int)metadataSize);
            return TryDetermineOffsetBase(rawStringOffset, headerSize, out offsetBase);
        }

        // Layout 3: GenXbf.dll layout where MetadataSize includes the header fields after the 12-byte prefix.
        if ((ulong)PrefixSize + metadataSize + nodeSize == totalUlong)
        {
            var candidateEnd = (ulong)PrefixSize + metadataSize;
            if (candidateEnd > (ulong)totalLength)
                return false;

            metadataSizeIncludesHeader = true;
            metadataEnd = (int)candidateEnd;

            // Distinguish 132-byte header vs 68-byte header by StringTableOffset and MinorFileVersion.
            var looksLikeWithHash =
                metadataEnd >= HeaderSizeWithHash &&
                (rawStringOffset == (ulong)(HeaderSizeWithHash - PrefixSize) ||
                 rawStringOffset == (ulong)HeaderSizeWithHash ||
                 (rawStringOffset == 0 && minorVersion >= 1));

            if (looksLikeWithHash)
            {
                hasHash = true;
                headerSize = HeaderSizeWithHash;
                return TryDetermineOffsetBase(rawStringOffset, headerSize, out offsetBase);
            }

            if (metadataEnd >= HeaderSizeWithoutHash)
            {
                hasHash = false;
                headerSize = HeaderSizeWithoutHash;
                return TryDetermineOffsetBase(rawStringOffset, headerSize, out offsetBase);
            }
        }

        return false;
    }

    private static bool TryDetermineOffsetBase(ulong rawStringOffset, int headerSize, out int offsetBase)
    {
        if (rawStringOffset == 0)
        {
            offsetBase = headerSize;
            return true;
        }

        if (rawStringOffset == (ulong)headerSize)
        {
            offsetBase = 0;
            return true;
        }

        if (rawStringOffset == (ulong)(headerSize - PrefixSize))
        {
            offsetBase = PrefixSize;
            return true;
        }

        offsetBase = 0;
        return false;
    }

    private static bool TryResolveTableOffset(
        ulong rawOffset,
        int offsetBase,
        int minAbsOffset,
        int maxAbsOffset,
        out int absOffset)
    {
        absOffset = 0;
        if (rawOffset > (ulong)maxAbsOffset)
            return false;

        var computed = rawOffset + (ulong)offsetBase;
        if (computed < (ulong)minAbsOffset || computed > (ulong)maxAbsOffset)
            return false;

        absOffset = (int)computed;
        return true;
    }

    private static bool TryParseStringTable(
        ReadOnlySpan<byte> slice,
        uint minorVersion,
        out List<string> strings,
        out bool nullTerminated)
    {
        strings = [];
        nullTerminated = minorVersion >= 1;

        if (slice.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(0, 4));
        if (count > MaxTableEntries)
            return false;

        if (count == 0)
            return slice.Length == 4;

        var preferNullTerminated = minorVersion >= 1;
        if (TryParseStringTableEntries(slice.Slice(4), count, preferNullTerminated, out strings))
        {
            nullTerminated = preferNullTerminated;
            return true;
        }

        if (TryParseStringTableEntries(slice.Slice(4), count, !preferNullTerminated, out strings))
        {
            nullTerminated = !preferNullTerminated;
            return true;
        }

        strings = [];
        return false;
    }

    private static bool TryParseStringTableEntries(
        ReadOnlySpan<byte> entriesSlice,
        uint count,
        bool expectNullTerminator,
        out List<string> strings)
    {
        var minBytesPerEntry = expectNullTerminator ? 6UL : 4UL;
        if ((ulong)count * minBytesPerEntry > (ulong)entriesSlice.Length)
        {
            strings = [];
            return false;
        }

        var result = new List<string>((int)Math.Min(count, 4096));
        var offset = 0;

        for (uint i = 0; i < count; i++)
        {
            if (entriesSlice.Length - offset < 4)
            {
                strings = [];
                return false;
            }

            var charLen = BinaryPrimitives.ReadUInt32LittleEndian(entriesSlice.Slice(offset, 4));
            offset += 4;

            var byteLenUlong = (ulong)charLen * 2UL;
            var trailerBytes = expectNullTerminator ? 2UL : 0UL;
            if (byteLenUlong + trailerBytes > (ulong)(entriesSlice.Length - offset))
            {
                strings = [];
                return false;
            }

            var byteLen = (int)byteLenUlong;
            var str = byteLen == 0
                ? string.Empty
                : Encoding.Unicode.GetString(entriesSlice.Slice(offset, byteLen));
            offset += byteLen;

            if (expectNullTerminator)
            {
                if (entriesSlice[offset] != 0x00 || entriesSlice[offset + 1] != 0x00)
                {
                    strings = [];
                    return false;
                }
                offset += 2;
            }

            result.Add(str);
        }

        if (offset != entriesSlice.Length)
        {
            strings = [];
            return false;
        }

        strings = result;
        return true;
    }

    private static bool TryParseAssemblyTable(
        ReadOnlySpan<byte> slice,
        int stringCount,
        out List<XbfAssemblyEntry> assemblies)
    {
        assemblies = [];
        if (slice.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(0, 4));
        if (count > MaxTableEntries || (ulong)count * 8UL != (ulong)(slice.Length - 4))
            return false;

        var result = new List<XbfAssemblyEntry>((int)count);
        var offset = 4;
        for (uint i = 0; i < count; i++)
        {
            var providerKind = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset, 4));
            var stringId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset + 4, 4));
            offset += 8;

            if (stringId >= (uint)stringCount)
                return false;

            result.Add(new XbfAssemblyEntry
            {
                ProviderKind = providerKind,
                StringId = stringId
            });
        }

        assemblies = result;
        return true;
    }

    private static bool TryParseTypeNamespaceTable(
        ReadOnlySpan<byte> slice,
        int assemblyCount,
        int stringCount,
        out List<XbfTypeNamespaceEntry> typeNamespaces)
    {
        typeNamespaces = [];
        if (slice.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(0, 4));
        if (count > MaxTableEntries || (ulong)count * 8UL != (ulong)(slice.Length - 4))
            return false;

        var result = new List<XbfTypeNamespaceEntry>((int)count);
        var offset = 4;
        for (uint i = 0; i < count; i++)
        {
            var assemblyId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset, 4));
            var stringId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset + 4, 4));
            offset += 8;

            if (assemblyId >= (uint)assemblyCount || stringId >= (uint)stringCount)
                return false;

            result.Add(new XbfTypeNamespaceEntry
            {
                AssemblyId = assemblyId,
                StringId = stringId
            });
        }

        typeNamespaces = result;
        return true;
    }

    private static bool TryParseTypeTable(
        ReadOnlySpan<byte> slice,
        int typeNamespaceCount,
        int stringCount,
        out List<XbfTypeEntry> types)
    {
        types = [];
        if (slice.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(0, 4));
        if (count > MaxTableEntries || (ulong)count * 12UL != (ulong)(slice.Length - 4))
            return false;

        var result = new List<XbfTypeEntry>((int)count);
        var offset = 4;
        for (uint i = 0; i < count; i++)
        {
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset, 4));
            var typeNamespaceId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset + 4, 4));
            var stringId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset + 8, 4));
            offset += 12;

            if (typeNamespaceId >= (uint)typeNamespaceCount || stringId >= (uint)stringCount)
                return false;

            result.Add(new XbfTypeEntry
            {
                Flags = flags,
                TypeNamespaceId = typeNamespaceId,
                StringId = stringId
            });
        }

        types = result;
        return true;
    }

    private static bool TryParsePropertyTable(
        ReadOnlySpan<byte> slice,
        int typeCount,
        int stringCount,
        out List<XbfPropertyEntry> properties)
    {
        properties = [];
        if (slice.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(0, 4));
        if (count > MaxTableEntries || (ulong)count * 12UL != (ulong)(slice.Length - 4))
            return false;

        var result = new List<XbfPropertyEntry>((int)count);
        var offset = 4;
        for (uint i = 0; i < count; i++)
        {
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset, 4));
            var typeId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset + 4, 4));
            var stringId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset + 8, 4));
            offset += 12;

            if (typeId >= (uint)typeCount || stringId >= (uint)stringCount)
                return false;

            result.Add(new XbfPropertyEntry
            {
                Flags = flags,
                TypeId = typeId,
                StringId = stringId
            });
        }

        properties = result;
        return true;
    }

    private static bool TryParseXmlNamespaceTable(
        ReadOnlySpan<byte> slice,
        int stringCount,
        out List<XbfXmlNamespaceEntry> xmlNamespaces)
    {
        xmlNamespaces = [];
        if (slice.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(0, 4));
        if (count > MaxTableEntries || (ulong)count * 4UL != (ulong)(slice.Length - 4))
            return false;

        var result = new List<XbfXmlNamespaceEntry>((int)count);
        var offset = 4;
        for (uint i = 0; i < count; i++)
        {
            var stringId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(offset, 4));
            offset += 4;

            if (stringId >= (uint)stringCount)
                return false;

            result.Add(new XbfXmlNamespaceEntry
            {
                StringId = stringId
            });
        }

        xmlNamespaces = result;
        return true;
    }

    private static string NormalizeAssemblySimpleName(string? rawAssemblyName)
    {
        var simple = XamlRenameMap.GetAssemblySimpleName(rawAssemblyName);
        if (simple.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            simple.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return simple[..^4];
        }

        if (simple.EndsWith(".winmd", StringComparison.OrdinalIgnoreCase))
            return simple[..^6];

        return simple;
    }

    private static string ResolveEffectiveAssembly(string entryAsm, string currentAsm) =>
        string.IsNullOrEmpty(entryAsm) ? currentAsm : entryAsm;

    private static bool TryResolveNamespaceWithFallback(
        XamlRenameMap map,
        string entryAsm,
        string currentAsm,
        string oldNamespace,
        out string newNamespace)
    {
        if (string.IsNullOrEmpty(oldNamespace))
        {
            newNamespace = string.Empty;
            return false;
        }

        var effectiveAsm = ResolveEffectiveAssembly(entryAsm, currentAsm);
        if (map.TryResolveNamespace(effectiveAsm, oldNamespace, out newNamespace))
            return true;

        if (!string.IsNullOrEmpty(currentAsm) &&
            string.Equals(effectiveAsm, currentAsm, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(effectiveAsm, currentAsm, StringComparison.Ordinal) &&
            map.TryResolveNamespace(currentAsm, oldNamespace, out newNamespace))
        {
            return true;
        }

        newNamespace = string.Empty;
        return false;
    }

    private static bool TryResolveMember(
        XamlRenameMap map,
        string ownerAsm,
        string currentAsm,
        string ownerOldFullName,
        string oldMemberName,
        out string newMemberName)
    {
        if (TryResolveMemberForAssembly(map, ownerAsm, ownerOldFullName, oldMemberName, out newMemberName))
            return true;

        if (!string.IsNullOrEmpty(currentAsm) &&
            string.Equals(ownerAsm, currentAsm, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ownerAsm, currentAsm, StringComparison.Ordinal) &&
            TryResolveMemberForAssembly(map, currentAsm, ownerOldFullName, oldMemberName, out newMemberName))
        {
            return true;
        }

        newMemberName = string.Empty;
        return false;
    }

    private static bool TryResolveMemberForAssembly(
        XamlRenameMap map,
        string asm,
        string ownerOldFullName,
        string oldMemberName,
        out string newMemberName) =>
        map.TryResolveProperty(asm, ownerOldFullName, oldMemberName, out newMemberName) ||
        map.TryResolveEvent(asm, ownerOldFullName, oldMemberName, out newMemberName) ||
        map.TryResolveField(asm, ownerOldFullName, oldMemberName, out newMemberName);

    private static bool TryRewriteXmlNamespace(
        string xmlNamespace,
        string currentAsm,
        XamlRenameMap map,
        out string rewritten)
    {
        rewritten = xmlNamespace;

        if (xmlNamespace.StartsWith(UsingPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var prefix = xmlNamespace[..UsingPrefix.Length];
            var rest = xmlNamespace[UsingPrefix.Length..];
            var semi = rest.IndexOf(';');
            var clrNs = (semi >= 0 ? rest[..semi] : rest).Trim();
            var suffix = semi >= 0 ? rest[semi..] : string.Empty;

            if (clrNs.Length == 0)
                return false;

            string? explicitAsm = null;
            if (suffix.Length > 0)
            {
                const string asmMarker = ";assembly=";
                var asmIdx = suffix.IndexOf(asmMarker, StringComparison.OrdinalIgnoreCase);
                if (asmIdx >= 0)
                {
                    var asmRest = suffix[(asmIdx + asmMarker.Length)..];
                    var nextSemi = asmRest.IndexOf(';');
                    explicitAsm = NormalizeAssemblySimpleName(nextSemi >= 0 ? asmRest[..nextSemi] : asmRest);
                }
            }

            var targetAsm = string.IsNullOrEmpty(explicitAsm) ? currentAsm : explicitAsm;
            if (!TryResolveNamespaceWithFallback(map, targetAsm, currentAsm, clrNs, out var newNs) ||
                string.Equals(newNs, clrNs, StringComparison.Ordinal))
            {
                return false;
            }

            rewritten = $"{prefix}{newNs}{suffix}";
            return true;
        }

        if (XamlResourceRewriter.TryParseClrNamespace(xmlNamespace, out var parsedClrNs, out var parsedAsm, out var parsedSuffix))
        {
            var prefix = xmlNamespace[..ClrNamespacePrefix.Length];
            var targetAsm = string.IsNullOrEmpty(parsedAsm) ? currentAsm : NormalizeAssemblySimpleName(parsedAsm);
            if (!TryResolveNamespaceWithFallback(map, targetAsm, currentAsm, parsedClrNs, out var newNs) ||
                string.Equals(newNs, parsedClrNs, StringComparison.Ordinal))
            {
                return false;
            }

            rewritten = $"{prefix}{newNs}{parsedSuffix}";
            return true;
        }

        return false;
    }

    private static void SplitRuntimeFullName(string runtimeFullName, out string ns, out string shortName)
    {
        var normalized = XamlRenameMap.NormalizeRuntimeFullName(runtimeFullName);
        var plus = normalized.IndexOf('+');
        var searchSlice = plus >= 0 ? normalized[..plus] : normalized;
        var lastDot = searchSlice.LastIndexOf('.');
        if (lastDot >= 0)
        {
            ns = normalized[..lastDot];
            shortName = normalized[(lastDot + 1)..];
        }
        else
        {
            ns = string.Empty;
            shortName = normalized;
        }
    }

    private static void WriteUInt32(MemoryStream ms, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        ms.Write(buf);
    }
}
