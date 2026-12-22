using System.Buffers.Binary;
using System.Text;

namespace Obfy.Core.Utilities;

/// <summary>
/// WPF BAML record type identifiers (<c>0x00..0x38</c>).
/// </summary>
public enum BamlRecordType : byte
{
    Unknown = 0x00,
    DocumentStart = 0x01,
    DocumentEnd = 0x02,
    ElementStart = 0x03,
    ElementEnd = 0x04,
    Property = 0x05,
    PropertyCustom = 0x06,
    PropertyComplexStart = 0x07,
    PropertyComplexEnd = 0x08,
    PropertyArrayStart = 0x09,
    PropertyArrayEnd = 0x0A,
    PropertyIListStart = 0x0B,
    PropertyIListEnd = 0x0C,
    PropertyIDictionaryStart = 0x0D,
    PropertyIDictionaryEnd = 0x0E,
    LiteralContent = 0x0F,
    Text = 0x10,
    TextWithConverter = 0x11,
    RoutedEvent = 0x12,
    ClrEvent = 0x13,
    XmlnsProperty = 0x14,
    XmlAttribute = 0x15,
    ProcessingInstruction = 0x16,
    Comment = 0x17,
    DefTag = 0x18,
    DefAttribute = 0x19,
    EndAttributes = 0x1A,
    PIMapping = 0x1B,
    AssemblyInfo = 0x1C,
    TypeInfo = 0x1D,
    TypeSerializerInfo = 0x1E,
    AttributeInfo = 0x1F,
    StringInfo = 0x20,
    PropertyStringReference = 0x21,
    PropertyTypeReference = 0x22,
    PropertyWithExtension = 0x23,
    PropertyWithConverter = 0x24,
    DeferableContentStart = 0x25,
    DefAttributeKeyString = 0x26,
    DefAttributeKeyType = 0x27,
    KeyElementStart = 0x28,
    KeyElementEnd = 0x29,
    ConstructorParametersStart = 0x2A,
    ConstructorParametersEnd = 0x2B,
    ConstructorParameterType = 0x2C,
    ConnectionId = 0x2D,
    ContentProperty = 0x2E,
    NamedElementStart = 0x2F,
    StaticResourceStart = 0x30,
    StaticResourceEnd = 0x31,
    StaticResourceId = 0x32,
    TextWithId = 0x33,
    PresentationOptionsAttribute = 0x34,
    LineNumberAndPosition = 0x35,
    LinePosition = 0x36,
    OptimizedStaticResource = 0x37,
    PropertyWithStaticResourceId = 0x38
}

/// <summary>
/// Common interface for deferred resource dictionary key records (<c>0x26</c>, <c>0x27</c>, <c>0x28</c>).
/// </summary>
public interface IBamlDictionaryKeyRecord
{
    int ValuePosition { get; set; }
    bool Shared { get; set; }
    bool SharedSet { get; set; }
    BamlRecord? TargetValueRecord { get; set; }
}

/// <summary>
/// Base class for all structured BAML records.
/// </summary>
public abstract class BamlRecord
{
    public abstract BamlRecordType RecordType { get; }
    public int OriginalOffset { get; internal set; }
    public int OriginalEndOffset { get; internal set; }
    internal abstract bool IsVariableSized { get; }
    internal abstract bool IsUnframed { get; }
    internal abstract void WritePayload(MemoryStream payload);
}

public sealed class BamlDocumentStartRecord : BamlRecord
{
    public bool LoadAsync { get; set; }
    public int MaxAsyncRecords { get; set; }
    public bool DebugBaml { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.DocumentStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        payload.WriteByte(LoadAsync ? (byte)1 : (byte)0);
        BamlDocument.WriteInt32(payload, MaxAsyncRecords);
        payload.WriteByte(DebugBaml ? (byte)1 : (byte)0);
    }
}

public sealed class BamlDocumentEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.DocumentEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlElementStartRecord : BamlRecord
{
    public short TypeId { get; set; }
    public byte Flags { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.ElementStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, TypeId);
        payload.WriteByte(Flags);
    }
}

public sealed class BamlElementEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.ElementEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlPropertyRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public string Value { get; set; } = string.Empty;
    public override BamlRecordType RecordType => BamlRecordType.Property;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteBamlString(payload, Value);
    }
}

public sealed class BamlPropertyCustomRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public short SerializerTypeId { get; set; }
    public byte[] RawData { get; set; } = [];
    public override BamlRecordType RecordType => BamlRecordType.PropertyCustom;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    /// <summary>
    /// Attempts to decode a WPF custom <c>DependencyProperty</c> payload when
    /// <c>(SerializerTypeId &amp; 0x0FFF) == 137</c> and the <c>0x4000</c> flag is set, and the
    /// payload is unambiguously <c>[Int16 ownerTypeId &gt;= 0][exact 7-bit UTF-8 propertyName]</c>.
    /// </summary>
    public bool TryDecodeDependencyPropertyPayload(out short ownerTypeId, out string propertyName)
    {
        ownerTypeId = 0;
        propertyName = string.Empty;

        if ((SerializerTypeId & BamlDocument.TypeIdMask) != BamlDocument.DependencyPropertyConverterId ||
            (SerializerTypeId & BamlDocument.ValueTypeIdMask) == 0)
        {
            return false;
        }

        if (RawData.Length < 3)
            return false;

        var candidateOwner = BinaryPrimitives.ReadInt16LittleEndian(RawData);
        if (candidateOwner < 0)
            return false;

        var offset = 2;
        if (!BamlDocument.TryReadBamlString(RawData, ref offset, RawData.Length, out var candidateName))
            return false;

        if (offset != RawData.Length)
            return false;

        ownerTypeId = candidateOwner;
        propertyName = candidateName;
        return true;
    }

    /// <summary>
    /// Encodes a WPF custom <c>DependencyProperty</c> payload as
    /// <c>[Int16 ownerTypeId][7-bit UTF-8 propertyName]</c>.
    /// </summary>
    public static byte[] EncodeDependencyPropertyPayload(short ownerTypeId, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(propertyName);
        using var ms = new MemoryStream();
        BamlDocument.WriteInt16(ms, ownerTypeId);
        BamlDocument.WriteBamlString(ms, propertyName);
        return ms.ToArray();
    }

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteInt16(payload, SerializerTypeId);
        payload.Write(RawData);
    }
}

public sealed class BamlPropertyComplexStartRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyComplexStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, AttributeId);
}

public sealed class BamlPropertyComplexEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.PropertyComplexEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlPropertyArrayStartRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyArrayStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, AttributeId);
}

public sealed class BamlPropertyArrayEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.PropertyArrayEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlPropertyIListStartRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyIListStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, AttributeId);
}

public sealed class BamlPropertyIListEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.PropertyIListEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlPropertyIDictionaryStartRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyIDictionaryStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, AttributeId);
}

public sealed class BamlPropertyIDictionaryEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.PropertyIDictionaryEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlLiteralContentRecord : BamlRecord
{
    public string Value { get; set; } = string.Empty;
    public int Reserved0 { get; set; }
    public int Reserved1 { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.LiteralContent;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteBamlString(payload, Value);
        BamlDocument.WriteInt32(payload, Reserved0);
        BamlDocument.WriteInt32(payload, Reserved1);
    }
}

public sealed class BamlTextRecord : BamlRecord
{
    public string Value { get; set; } = string.Empty;
    public override BamlRecordType RecordType => BamlRecordType.Text;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteBamlString(payload, Value);
}

public sealed class BamlTextWithConverterRecord : BamlRecord
{
    public string Value { get; set; } = string.Empty;
    public short ConverterTypeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.TextWithConverter;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteBamlString(payload, Value);
        BamlDocument.WriteInt16(payload, ConverterTypeId);
    }
}

public sealed class BamlRoutedEventRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public string Value { get; set; } = string.Empty;
    public override BamlRecordType RecordType => BamlRecordType.RoutedEvent;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteBamlString(payload, Value);
    }
}

public sealed class BamlXmlnsPropertyRecord : BamlRecord
{
    public string Prefix { get; set; } = string.Empty;
    public string XmlNamespace { get; set; } = string.Empty;
    public short[] AssemblyIds { get; set; } = [];
    public override BamlRecordType RecordType => BamlRecordType.XmlnsProperty;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteBamlString(payload, Prefix);
        BamlDocument.WriteBamlString(payload, XmlNamespace);
        BamlDocument.WriteInt16(payload, checked((short)AssemblyIds.Length));
        foreach (var id in AssemblyIds)
            BamlDocument.WriteInt16(payload, id);
    }
}

public sealed class BamlDefAttributeRecord : BamlRecord
{
    public string Value { get; set; } = string.Empty;
    public short NameId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.DefAttribute;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteBamlString(payload, Value);
        BamlDocument.WriteInt16(payload, NameId);
    }
}

public sealed class BamlPIMappingRecord : BamlRecord
{
    public string XmlNamespace { get; set; } = string.Empty;
    public string ClrNamespace { get; set; } = string.Empty;
    public short AssemblyId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PIMapping;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteBamlString(payload, XmlNamespace);
        BamlDocument.WriteBamlString(payload, ClrNamespace);
        BamlDocument.WriteInt16(payload, AssemblyId);
    }
}

public sealed class BamlAssemblyInfoRecord : BamlRecord
{
    public short AssemblyId { get; set; }
    public string AssemblyFullName { get; set; } = string.Empty;
    public override BamlRecordType RecordType => BamlRecordType.AssemblyInfo;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AssemblyId);
        BamlDocument.WriteBamlString(payload, AssemblyFullName);
    }
}

public sealed class BamlTypeInfoRecord : BamlRecord
{
    public short TypeId { get; set; }
    public short AssemblyIdAndFlags { get; set; }
    public string TypeFullName { get; set; } = string.Empty;
    public short AssemblyId => (short)(AssemblyIdAndFlags & BamlDocument.TypeIdMask);
    public short Flags => (short)(AssemblyIdAndFlags & unchecked((short)0xF000));
    public override BamlRecordType RecordType => BamlRecordType.TypeInfo;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, TypeId);
        BamlDocument.WriteInt16(payload, AssemblyIdAndFlags);
        BamlDocument.WriteBamlString(payload, TypeFullName);
    }
}

public sealed class BamlTypeSerializerInfoRecord : BamlRecord
{
    public short TypeId { get; set; }
    public short AssemblyIdAndFlags { get; set; }
    public string TypeFullName { get; set; } = string.Empty;
    public short SerializerTypeId { get; set; }
    public short AssemblyId => (short)(AssemblyIdAndFlags & BamlDocument.TypeIdMask);
    public short Flags => (short)(AssemblyIdAndFlags & unchecked((short)0xF000));
    public override BamlRecordType RecordType => BamlRecordType.TypeSerializerInfo;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, TypeId);
        BamlDocument.WriteInt16(payload, AssemblyIdAndFlags);
        BamlDocument.WriteBamlString(payload, TypeFullName);
        BamlDocument.WriteInt16(payload, SerializerTypeId);
    }
}

public sealed class BamlAttributeInfoRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public short OwnerTypeId { get; set; }
    public byte AttributeUsage { get; set; }
    public string Name { get; set; } = string.Empty;
    public override BamlRecordType RecordType => BamlRecordType.AttributeInfo;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteInt16(payload, OwnerTypeId);
        payload.WriteByte(AttributeUsage);
        BamlDocument.WriteBamlString(payload, Name);
    }
}

public sealed class BamlStringInfoRecord : BamlRecord
{
    public short StringId { get; set; }
    public string Value { get; set; } = string.Empty;
    public override BamlRecordType RecordType => BamlRecordType.StringInfo;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, StringId);
        BamlDocument.WriteBamlString(payload, Value);
    }
}

public sealed class BamlPropertyStringReferenceRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public short StringId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyStringReference;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteInt16(payload, StringId);
    }
}

public sealed class BamlPropertyTypeReferenceRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public short TypeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyTypeReference;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteInt16(payload, TypeId);
    }
}

public sealed class BamlPropertyWithExtensionRecord : BamlRecord
{
    public const short ExtensionIdMask = 0x0FFF;
    public const short StaticExtensionValueMask = 0x2000;
    public const short TypeExtensionValueMask = 0x4000;

    public short AttributeId { get; set; }
    public short ExtensionTypeIdAndFlags { get; set; }
    public short ValueId { get; set; }
    public short ExtensionTypeId => (short)(ExtensionTypeIdAndFlags & ExtensionIdMask);
    public bool IsTypeValue => (ExtensionTypeIdAndFlags & TypeExtensionValueMask) != 0;
    public bool IsStaticValue => (ExtensionTypeIdAndFlags & StaticExtensionValueMask) != 0;
    public override BamlRecordType RecordType => BamlRecordType.PropertyWithExtension;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteInt16(payload, ExtensionTypeIdAndFlags);
        BamlDocument.WriteInt16(payload, ValueId);
    }
}

public sealed class BamlPropertyWithConverterRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public string Value { get; set; } = string.Empty;
    public short ConverterTypeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyWithConverter;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteBamlString(payload, Value);
        BamlDocument.WriteInt16(payload, ConverterTypeId);
    }
}

public sealed class BamlDeferableContentStartRecord : BamlRecord
{
    public int ContentSize { get; set; }
    public BamlRecord? EndBoundaryRecord { get; set; }
    internal bool EndBoundaryIsDocumentEnd { get; set; }
    public BamlRecord? ValuesStartRecord { get; set; }
    public List<IBamlDictionaryKeyRecord> Keys { get; } = [];
    public override BamlRecordType RecordType => BamlRecordType.DeferableContentStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt32(payload, ContentSize);
}

public sealed class BamlDefAttributeKeyStringRecord : BamlRecord, IBamlDictionaryKeyRecord
{
    public short ValueId { get; set; }
    public int ValuePosition { get; set; }
    public bool Shared { get; set; }
    public bool SharedSet { get; set; }
    public BamlRecord? TargetValueRecord { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.DefAttributeKeyString;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, ValueId);
        BamlDocument.WriteInt32(payload, ValuePosition);
        payload.WriteByte(Shared ? (byte)1 : (byte)0);
        payload.WriteByte(SharedSet ? (byte)1 : (byte)0);
    }
}

public sealed class BamlDefAttributeKeyTypeRecord : BamlRecord, IBamlDictionaryKeyRecord
{
    public short TypeId { get; set; }
    public byte Flags { get; set; }
    public int ValuePosition { get; set; }
    public bool Shared { get; set; }
    public bool SharedSet { get; set; }
    public BamlRecord? TargetValueRecord { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.DefAttributeKeyType;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, TypeId);
        payload.WriteByte(Flags);
        BamlDocument.WriteInt32(payload, ValuePosition);
        payload.WriteByte(Shared ? (byte)1 : (byte)0);
        payload.WriteByte(SharedSet ? (byte)1 : (byte)0);
    }
}

public sealed class BamlKeyElementStartRecord : BamlRecord, IBamlDictionaryKeyRecord
{
    public short TypeId { get; set; }
    public byte Flags { get; set; }
    public int ValuePosition { get; set; }
    public bool Shared { get; set; }
    public bool SharedSet { get; set; }
    public BamlRecord? TargetValueRecord { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.KeyElementStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, TypeId);
        payload.WriteByte(Flags);
        BamlDocument.WriteInt32(payload, ValuePosition);
        payload.WriteByte(Shared ? (byte)1 : (byte)0);
        payload.WriteByte(SharedSet ? (byte)1 : (byte)0);
    }
}

public sealed class BamlKeyElementEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.KeyElementEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlConstructorParametersStartRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.ConstructorParametersStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlConstructorParametersEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.ConstructorParametersEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlConstructorParameterTypeRecord : BamlRecord
{
    public short TypeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.ConstructorParameterType;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, TypeId);
}

public sealed class BamlConnectionIdRecord : BamlRecord
{
    public int ConnectionId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.ConnectionId;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt32(payload, ConnectionId);
}

public sealed class BamlContentPropertyRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.ContentProperty;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, AttributeId);
}

public sealed class BamlNamedElementStartRecord : BamlRecord
{
    public short TypeId { get; set; }
    public string RuntimeName { get; set; } = string.Empty;
    public override BamlRecordType RecordType => BamlRecordType.NamedElementStart;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => true;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, TypeId);
        BamlDocument.WriteBamlString(payload, RuntimeName);
    }
}

public sealed class BamlStaticResourceStartRecord : BamlRecord
{
    public short TypeId { get; set; }
    public byte Flags { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.StaticResourceStart;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, TypeId);
        payload.WriteByte(Flags);
    }
}

public sealed class BamlStaticResourceEndRecord : BamlRecord
{
    public override BamlRecordType RecordType => BamlRecordType.StaticResourceEnd;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) { }
}

public sealed class BamlStaticResourceIdRecord : BamlRecord
{
    public short StaticResourceId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.StaticResourceId;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, StaticResourceId);
}

public sealed class BamlTextWithIdRecord : BamlRecord
{
    public short ValueId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.TextWithId;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt16(payload, ValueId);
}

public sealed class BamlPresentationOptionsAttributeRecord : BamlRecord
{
    public string Value { get; set; } = string.Empty;
    public short NameId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PresentationOptionsAttribute;
    internal override bool IsVariableSized => true;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteBamlString(payload, Value);
        BamlDocument.WriteInt16(payload, NameId);
    }
}

public sealed class BamlLineNumberAndPositionRecord : BamlRecord
{
    public int LineNumber { get; set; }
    public int LinePosition { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.LineNumberAndPosition;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt32(payload, LineNumber);
        BamlDocument.WriteInt32(payload, LinePosition);
    }
}

public sealed class BamlLinePositionRecord : BamlRecord
{
    public int LinePosition { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.LinePosition;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;
    internal override void WritePayload(MemoryStream payload) => BamlDocument.WriteInt32(payload, LinePosition);
}

public sealed class BamlOptimizedStaticResourceRecord : BamlRecord
{
    public byte Flags { get; set; }
    public short ValueId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.OptimizedStaticResource;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        payload.WriteByte(Flags);
        BamlDocument.WriteInt16(payload, ValueId);
    }
}

public sealed class BamlPropertyWithStaticResourceIdRecord : BamlRecord
{
    public short AttributeId { get; set; }
    public short StaticResourceId { get; set; }
    public override BamlRecordType RecordType => BamlRecordType.PropertyWithStaticResourceId;
    internal override bool IsVariableSized => false;
    internal override bool IsUnframed => false;

    internal override void WritePayload(MemoryStream payload)
    {
        BamlDocument.WriteInt16(payload, AttributeId);
        BamlDocument.WriteInt16(payload, StaticResourceId);
    }
}

/// <summary>
/// Structured, dnlib-independent reader and writer for compiled WPF BAML streams.
/// Supports byte-exact roundtrips, two-pass <see cref="BamlDeferableContentStartRecord"/> and
/// <see cref="IBamlDictionaryKeyRecord"/> offset recalculation, and shared
/// <see cref="BamlStringInfoRecord"/> cloning.
/// </summary>
public sealed class BamlDocument
{
    public const string ExpectedSignature = "MSBAML";
    public const short TypeIdMask = 0x0FFF;
    public const short ValueTypeIdMask = 0x4000;
    public const short DependencyPropertyConverterId = 137;

    public string Signature { get; set; } = ExpectedSignature;
    public short ReaderMajor { get; set; }
    public short ReaderMinor { get; set; } = 96;
    public short UpdaterMajor { get; set; }
    public short UpdaterMinor { get; set; } = 96;
    public short WriterMajor { get; set; }
    public short WriterMinor { get; set; } = 96;
    public List<BamlRecord> Records { get; } = [];

    /// <summary>
    /// Attempts to parse a complete BAML stream into a structured <see cref="BamlDocument"/>.
    /// Fails closed on unknown records, truncated fields, framing mismatches, or misaligned
    /// deferred content / dictionary key offsets.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> baml, out BamlDocument? document, out string? error)
    {
        document = null;
        error = null;

        if (baml.Length < 4)
        {
            error = "BAML stream is shorter than the signature length prefix.";
            return false;
        }

        var sigLen = BinaryPrimitives.ReadInt32LittleEndian(baml);
        if (sigLen <= 0 || (sigLen & 1) != 0 || sigLen > baml.Length - 4)
        {
            error = "BAML signature length prefix is invalid.";
            return false;
        }

        var pad = (4 - (sigLen % 4)) % 4;
        const int versionBytes = 12;
        if (pad + versionBytes > baml.Length - 4 - sigLen)
        {
            error = "BAML header is truncated.";
            return false;
        }

        var signature = Encoding.Unicode.GetString(baml.Slice(4, sigLen));
        if (!string.Equals(signature, ExpectedSignature, StringComparison.Ordinal))
        {
            error = $"Unexpected BAML signature '{signature}'.";
            return false;
        }

        var offset = 4 + sigLen + pad;
        var doc = new BamlDocument
        {
            Signature = signature,
            ReaderMajor = ReadInt16(baml, ref offset),
            ReaderMinor = ReadInt16(baml, ref offset),
            UpdaterMajor = ReadInt16(baml, ref offset),
            UpdaterMinor = ReadInt16(baml, ref offset),
            WriterMajor = ReadInt16(baml, ref offset),
            WriterMinor = ReadInt16(baml, ref offset)
        };

        var offsetToIndex = new Dictionary<int, int>();
        var sawDocumentEnd = false;

        while (offset < baml.Length)
        {
            var recordStart = offset;
            offsetToIndex[recordStart] = doc.Records.Count;

            var recordType = (BamlRecordType)baml[offset++];
            if (!TryReadRecord(baml, recordType, ref offset, out var record, out error))
                return false;

            record.OriginalOffset = recordStart;
            record.OriginalEndOffset = offset;
            doc.Records.Add(record);

            if (recordType == BamlRecordType.DocumentEnd)
            {
                sawDocumentEnd = true;
                if (offset != baml.Length)
                {
                    error = $"Unexpected trailing bytes after DocumentEnd at offset {offset}.";
                    return false;
                }

                break;
            }
        }

        if (doc.Records.Count == 0)
        {
            error = "BAML stream contains no records.";
            return false;
        }

        if (!sawDocumentEnd)
        {
            error = "BAML stream is missing DocumentEnd.";
            return false;
        }

        if (!ResolveDeferredBlocks(doc, offsetToIndex, baml.Length, out error))
            return false;

        document = doc;
        return true;
    }

    /// <summary>
    /// Serializes the document to BAML bytes with exact 7-bit varint framing and two-pass
    /// back-patching of <see cref="BamlDeferableContentStartRecord"/> and
    /// <see cref="IBamlDictionaryKeyRecord"/> offsets.
    /// </summary>
    public byte[] Write()
    {
        using var output = new MemoryStream();

        var sigBytes = Encoding.Unicode.GetBytes(Signature);
        WriteInt32(output, sigBytes.Length);
        output.Write(sigBytes);
        var pad = (4 - (sigBytes.Length % 4)) % 4;
        for (var i = 0; i < pad; i++)
            output.WriteByte(0);

        WriteInt16(output, ReaderMajor);
        WriteInt16(output, ReaderMinor);
        WriteInt16(output, UpdaterMajor);
        WriteInt16(output, UpdaterMinor);
        WriteInt16(output, WriterMajor);
        WriteInt16(output, WriterMinor);

        var startOffsets = new Dictionary<BamlRecord, int>(ReferenceEqualityComparer.Instance);
        var endOffsets = new Dictionary<BamlRecord, int>(ReferenceEqualityComparer.Instance);
        var deferPatchPositions = new List<(BamlDeferableContentStartRecord Record, int PatchOffset)>();
        var keyPatchPositions = new List<(BamlDeferableContentStartRecord Block, IBamlDictionaryKeyRecord Key, int PatchOffset)>();

        var activeKeyToBlock = new Dictionary<IBamlDictionaryKeyRecord, BamlDeferableContentStartRecord>(ReferenceEqualityComparer.Instance);
        foreach (var record in Records)
        {
            if (record is BamlDeferableContentStartRecord defer)
            {
                foreach (var key in defer.Keys)
                    activeKeyToBlock[key] = defer;
            }
        }

        using var payload = new MemoryStream();

        foreach (var record in Records)
        {
            var recordStart = checked((int)output.Position);
            startOffsets[record] = recordStart;

            payload.SetLength(0);
            record.WritePayload(payload);
            var payloadLen = checked((int)payload.Length);

            output.WriteByte((byte)record.RecordType);

            int payloadStartOffset;
            if (record.IsVariableSized && !record.IsUnframed)
            {
                var totalSize = ComputeVariableRecordTotalSize(payloadLen);
                Write7BitEncodedInt(output, totalSize);
                payloadStartOffset = checked((int)output.Position);
            }
            else
            {
                payloadStartOffset = checked((int)output.Position);
            }

            if (payloadLen > 0)
            {
                output.Write(payload.GetBuffer(), 0, payloadLen);
            }

            var recordEnd = checked((int)output.Position);
            endOffsets[record] = recordEnd;

            switch (record)
            {
                case BamlDeferableContentStartRecord defer:
                    deferPatchPositions.Add((defer, payloadStartOffset));
                    break;
                case BamlDefAttributeKeyStringRecord keyStr when activeKeyToBlock.TryGetValue(keyStr, out var block):
                    keyPatchPositions.Add((block, keyStr, payloadStartOffset + 2));
                    break;
                case BamlDefAttributeKeyTypeRecord keyType when activeKeyToBlock.TryGetValue(keyType, out var block):
                    keyPatchPositions.Add((block, keyType, payloadStartOffset + 3));
                    break;
                case BamlKeyElementStartRecord keyElem when activeKeyToBlock.TryGetValue(keyElem, out var block):
                    keyPatchPositions.Add((block, keyElem, payloadStartOffset + 3));
                    break;
            }
        }

        var result = output.ToArray();
        var documentEndOffset = result.Length;

        foreach (var (defer, patchOffset) in deferPatchPositions)
        {
            int endOffset;
            if (defer.EndBoundaryRecord is not null && startOffsets.TryGetValue(defer.EndBoundaryRecord, out var boundaryStart))
            {
                endOffset = boundaryStart;
            }
            else if (defer.EndBoundaryIsDocumentEnd)
            {
                endOffset = documentEndOffset;
            }
            else
            {
                continue;
            }

            var newContentSize = endOffset - endOffsets[defer];
            defer.ContentSize = newContentSize;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(patchOffset, 4), newContentSize);
        }

        foreach (var (block, key, patchOffset) in keyPatchPositions)
        {
            if (block.ValuesStartRecord is null || key.TargetValueRecord is null)
                continue;

            if (!startOffsets.TryGetValue(block.ValuesStartRecord, out var valuesStart) ||
                !startOffsets.TryGetValue(key.TargetValueRecord, out var targetStart))
            {
                continue;
            }

            var newValuePosition = targetStart - valuesStart;
            key.ValuePosition = newValuePosition;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(patchOffset, 4), newValuePosition);
        }

        return result;
    }

    /// <summary>
    /// Updates the string referenced by <paramref name="usageSite"/> to <paramref name="newValue"/>.
    /// If the existing <see cref="BamlStringInfoRecord"/> is referenced by more than one record (or
    /// <paramref name="existingStringId"/> is a negative built-in ID), allocates a fresh unique
    /// <see cref="BamlStringInfoRecord"/> and inserts it immediately after
    /// <see cref="BamlDocumentStartRecord"/> (outside deferred blocks and key tables) so unrelated
    /// sites sharing the same string ID and deferred offsets are never disturbed.
    /// </summary>
    public bool CloneOrUpdateStringInfo(
        short existingStringId,
        string newValue,
        BamlRecord usageSite,
        out short resultStringId)
    {
        ArgumentNullException.ThrowIfNull(newValue);
        ArgumentNullException.ThrowIfNull(usageSite);

        var usageIndex = Records.IndexOf(usageSite);
        if (usageIndex < 0)
        {
            resultStringId = existingStringId;
            return false;
        }

        BamlStringInfoRecord? existingRecord = null;
        var usedIds = new HashSet<short>();

        for (var i = 0; i < Records.Count; i++)
        {
            if (Records[i] is BamlStringInfoRecord strInfo)
            {
                usedIds.Add(strInfo.StringId);
                if (strInfo.StringId == existingStringId)
                    existingRecord = strInfo;
            }
        }

        if (existingRecord is not null && string.Equals(existingRecord.Value, newValue, StringComparison.Ordinal))
        {
            resultStringId = existingStringId;
            return true;
        }

        var refCount = existingStringId >= 0 ? CountStringReferences(existingStringId) : int.MaxValue;
        if (existingRecord is not null && refCount <= 1)
        {
            existingRecord.Value = newValue;
            resultStringId = existingStringId;
            return true;
        }

        short newId = -1;
        for (var candidate = 0; candidate <= short.MaxValue; candidate++)
        {
            var id = (short)candidate;
            if (!usedIds.Contains(id))
            {
                newId = id;
                break;
            }
        }

        if (newId < 0)
        {
            resultStringId = existingStringId;
            return false;
        }

        var cloned = new BamlStringInfoRecord
        {
            StringId = newId,
            Value = newValue
        };

        var docStartIndex = Records.FindIndex(static r => r is BamlDocumentStartRecord);
        var insertIndex = docStartIndex >= 0 ? docStartIndex + 1 : 0;

        Records.Insert(insertIndex, cloned);
        resultStringId = newId;
        return true;
    }

    private int CountStringReferences(short stringId)
    {
        var count = 0;
        foreach (var record in Records)
        {
            switch (record)
            {
                case BamlDefAttributeRecord defAttr when defAttr.NameId == stringId:
                case BamlPropertyStringReferenceRecord propStr when propStr.StringId == stringId:
                case BamlPropertyWithExtensionRecord propExt
                    when !propExt.IsTypeValue && !propExt.IsStaticValue && propExt.ValueId == stringId:
                case BamlTextWithIdRecord textId when textId.ValueId == stringId:
                case BamlDefAttributeKeyStringRecord keyStr when keyStr.ValueId == stringId:
                case BamlPresentationOptionsAttributeRecord presOpt when presOpt.NameId == stringId:
                case BamlOptimizedStaticResourceRecord optRes when optRes.ValueId == stringId:
                    count++;
                    break;
            }
        }

        return count;
    }

    private static bool TryReadRecord(
        ReadOnlySpan<byte> baml,
        BamlRecordType recordType,
        ref int offset,
        out BamlRecord record,
        out string? error)
    {
        record = null!;
        error = null;

        switch (recordType)
        {
            case BamlRecordType.DocumentStart:
                if (!HasBytes(baml, offset, 6, recordType, out error)) return false;
                record = new BamlDocumentStartRecord
                {
                    LoadAsync = baml[offset++] != 0,
                    MaxAsyncRecords = ReadInt32(baml, ref offset),
                    DebugBaml = baml[offset++] != 0
                };
                return true;

            case BamlRecordType.DocumentEnd:
                record = new BamlDocumentEndRecord();
                return true;

            case BamlRecordType.ElementStart:
                if (!HasBytes(baml, offset, 3, recordType, out error)) return false;
                record = new BamlElementStartRecord
                {
                    TypeId = ReadInt16(baml, ref offset),
                    Flags = baml[offset++]
                };
                return true;

            case BamlRecordType.ElementEnd:
                record = new BamlElementEndRecord();
                return true;

            case BamlRecordType.PropertyComplexStart:
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                record = new BamlPropertyComplexStartRecord { AttributeId = ReadInt16(baml, ref offset) };
                return true;

            case BamlRecordType.PropertyComplexEnd:
                record = new BamlPropertyComplexEndRecord();
                return true;

            case BamlRecordType.PropertyArrayStart:
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                record = new BamlPropertyArrayStartRecord { AttributeId = ReadInt16(baml, ref offset) };
                return true;

            case BamlRecordType.PropertyArrayEnd:
                record = new BamlPropertyArrayEndRecord();
                return true;

            case BamlRecordType.PropertyIListStart:
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                record = new BamlPropertyIListStartRecord { AttributeId = ReadInt16(baml, ref offset) };
                return true;

            case BamlRecordType.PropertyIListEnd:
                record = new BamlPropertyIListEndRecord();
                return true;

            case BamlRecordType.PropertyIDictionaryStart:
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                record = new BamlPropertyIDictionaryStartRecord { AttributeId = ReadInt16(baml, ref offset) };
                return true;

            case BamlRecordType.PropertyIDictionaryEnd:
                record = new BamlPropertyIDictionaryEndRecord();
                return true;

            case BamlRecordType.PropertyStringReference:
                if (!HasBytes(baml, offset, 4, recordType, out error)) return false;
                record = new BamlPropertyStringReferenceRecord
                {
                    AttributeId = ReadInt16(baml, ref offset),
                    StringId = ReadInt16(baml, ref offset)
                };
                return true;

            case BamlRecordType.PropertyTypeReference:
                if (!HasBytes(baml, offset, 4, recordType, out error)) return false;
                record = new BamlPropertyTypeReferenceRecord
                {
                    AttributeId = ReadInt16(baml, ref offset),
                    TypeId = ReadInt16(baml, ref offset)
                };
                return true;

            case BamlRecordType.PropertyWithExtension:
                if (!HasBytes(baml, offset, 6, recordType, out error)) return false;
                record = new BamlPropertyWithExtensionRecord
                {
                    AttributeId = ReadInt16(baml, ref offset),
                    ExtensionTypeIdAndFlags = ReadInt16(baml, ref offset),
                    ValueId = ReadInt16(baml, ref offset)
                };
                return true;

            case BamlRecordType.DeferableContentStart:
                if (!HasBytes(baml, offset, 4, recordType, out error)) return false;
                record = new BamlDeferableContentStartRecord { ContentSize = ReadInt32(baml, ref offset) };
                return true;

            case BamlRecordType.DefAttributeKeyType:
                if (!HasBytes(baml, offset, 9, recordType, out error)) return false;
                record = new BamlDefAttributeKeyTypeRecord
                {
                    TypeId = ReadInt16(baml, ref offset),
                    Flags = baml[offset++],
                    ValuePosition = ReadInt32(baml, ref offset),
                    Shared = baml[offset++] != 0,
                    SharedSet = baml[offset++] != 0
                };
                return true;

            case BamlRecordType.KeyElementStart:
                if (!HasBytes(baml, offset, 9, recordType, out error)) return false;
                record = new BamlKeyElementStartRecord
                {
                    TypeId = ReadInt16(baml, ref offset),
                    Flags = baml[offset++],
                    ValuePosition = ReadInt32(baml, ref offset),
                    Shared = baml[offset++] != 0,
                    SharedSet = baml[offset++] != 0
                };
                return true;

            case BamlRecordType.KeyElementEnd:
                record = new BamlKeyElementEndRecord();
                return true;

            case BamlRecordType.ConstructorParametersStart:
                record = new BamlConstructorParametersStartRecord();
                return true;

            case BamlRecordType.ConstructorParametersEnd:
                record = new BamlConstructorParametersEndRecord();
                return true;

            case BamlRecordType.ConstructorParameterType:
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                record = new BamlConstructorParameterTypeRecord { TypeId = ReadInt16(baml, ref offset) };
                return true;

            case BamlRecordType.ConnectionId:
                if (!HasBytes(baml, offset, 4, recordType, out error)) return false;
                record = new BamlConnectionIdRecord { ConnectionId = ReadInt32(baml, ref offset) };
                return true;

            case BamlRecordType.ContentProperty:
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                record = new BamlContentPropertyRecord { AttributeId = ReadInt16(baml, ref offset) };
                return true;

            case BamlRecordType.NamedElementStart:
                // Unframed variable-size record: Int16 TypeId + 7-bit UTF-8 RuntimeName.
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                var namedTypeId = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, baml.Length, out var runtimeName))
                {
                    error = "Truncated or invalid RuntimeName in NamedElementStart record.";
                    return false;
                }

                record = new BamlNamedElementStartRecord
                {
                    TypeId = namedTypeId,
                    RuntimeName = runtimeName
                };
                return true;

            case BamlRecordType.StaticResourceStart:
                if (!HasBytes(baml, offset, 3, recordType, out error)) return false;
                record = new BamlStaticResourceStartRecord
                {
                    TypeId = ReadInt16(baml, ref offset),
                    Flags = baml[offset++]
                };
                return true;

            case BamlRecordType.StaticResourceEnd:
                record = new BamlStaticResourceEndRecord();
                return true;

            case BamlRecordType.StaticResourceId:
                if (!HasBytes(baml, offset, 2, recordType, out error)) return false;
                record = new BamlStaticResourceIdRecord { StaticResourceId = ReadInt16(baml, ref offset) };
                return true;

            case BamlRecordType.LineNumberAndPosition:
                if (!HasBytes(baml, offset, 8, recordType, out error)) return false;
                record = new BamlLineNumberAndPositionRecord
                {
                    LineNumber = ReadInt32(baml, ref offset),
                    LinePosition = ReadInt32(baml, ref offset)
                };
                return true;

            case BamlRecordType.LinePosition:
                if (!HasBytes(baml, offset, 4, recordType, out error)) return false;
                record = new BamlLinePositionRecord { LinePosition = ReadInt32(baml, ref offset) };
                return true;

            case BamlRecordType.OptimizedStaticResource:
                if (!HasBytes(baml, offset, 3, recordType, out error)) return false;
                record = new BamlOptimizedStaticResourceRecord
                {
                    Flags = baml[offset++],
                    ValueId = ReadInt16(baml, ref offset)
                };
                return true;

            case BamlRecordType.PropertyWithStaticResourceId:
                if (!HasBytes(baml, offset, 4, recordType, out error)) return false;
                record = new BamlPropertyWithStaticResourceIdRecord
                {
                    AttributeId = ReadInt16(baml, ref offset),
                    StaticResourceId = ReadInt16(baml, ref offset)
                };
                return true;

            // Framed variable-sized records:
            case BamlRecordType.Property:
            case BamlRecordType.PropertyCustom:
            case BamlRecordType.LiteralContent:
            case BamlRecordType.Text:
            case BamlRecordType.TextWithConverter:
            case BamlRecordType.RoutedEvent:
            case BamlRecordType.XmlnsProperty:
            case BamlRecordType.DefAttribute:
            case BamlRecordType.PIMapping:
            case BamlRecordType.AssemblyInfo:
            case BamlRecordType.TypeInfo:
            case BamlRecordType.TypeSerializerInfo:
            case BamlRecordType.AttributeInfo:
            case BamlRecordType.StringInfo:
            case BamlRecordType.PropertyWithConverter:
            case BamlRecordType.DefAttributeKeyString:
            case BamlRecordType.TextWithId:
            case BamlRecordType.PresentationOptionsAttribute:
                return TryReadFramedRecord(baml, recordType, ref offset, out record, out error);

            default:
                error = $"Unsupported or unknown BAML record type 0x{(byte)recordType:X2} at offset {offset - 1}.";
                return false;
        }
    }

    private static bool TryReadFramedRecord(
        ReadOnlySpan<byte> baml,
        BamlRecordType recordType,
        ref int offset,
        out BamlRecord record,
        out string? error)
    {
        record = null!;
        error = null;

        var sizeFieldStart = offset;
        if (!TryRead7BitEncodedInt(baml, ref offset, baml.Length, out var totalSize))
        {
            error = $"Invalid 7-bit size prefix for BAML record {recordType} at offset {sizeFieldStart}.";
            return false;
        }

        var sizeFieldLength = offset - sizeFieldStart;
        var payloadSize = totalSize - sizeFieldLength;
        if (payloadSize < 0 || payloadSize > baml.Length - offset)
        {
            error = $"Invalid framed length {totalSize} for BAML record {recordType} at offset {sizeFieldStart}.";
            return false;
        }

        var payloadEnd = offset + payloadSize;

        switch (recordType)
        {
            case BamlRecordType.Property:
            {
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                var attrId = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                record = new BamlPropertyRecord { AttributeId = attrId, Value = value };
                break;
            }
            case BamlRecordType.PropertyCustom:
            {
                if (!HasBytes(baml, offset, 4, payloadEnd, recordType, out error)) return false;
                var attrId = ReadInt16(baml, ref offset);
                var serializerTypeId = ReadInt16(baml, ref offset);
                var rawData = baml.Slice(offset, payloadEnd - offset).ToArray();
                offset = payloadEnd;
                record = new BamlPropertyCustomRecord
                {
                    AttributeId = attrId,
                    SerializerTypeId = serializerTypeId,
                    RawData = rawData
                };
                break;
            }
            case BamlRecordType.LiteralContent:
            {
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                if (!HasBytes(baml, offset, 8, payloadEnd, recordType, out error)) return false;
                record = new BamlLiteralContentRecord
                {
                    Value = value,
                    Reserved0 = ReadInt32(baml, ref offset),
                    Reserved1 = ReadInt32(baml, ref offset)
                };
                break;
            }
            case BamlRecordType.Text:
            {
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                record = new BamlTextRecord { Value = value };
                break;
            }
            case BamlRecordType.TextWithConverter:
            {
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                record = new BamlTextWithConverterRecord
                {
                    Value = value,
                    ConverterTypeId = ReadInt16(baml, ref offset)
                };
                break;
            }
            case BamlRecordType.RoutedEvent:
            {
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                var attrId = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                record = new BamlRoutedEventRecord { AttributeId = attrId, Value = value };
                break;
            }
            case BamlRecordType.XmlnsProperty:
            {
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var prefix) ||
                    !TryReadBamlString(baml, ref offset, payloadEnd, out var xmlNs))
                {
                    return FailString(recordType, out error);
                }

                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                var count = ReadInt16(baml, ref offset);
                if (count < 0 || !HasBytes(baml, offset, count * 2, payloadEnd, recordType, out error))
                {
                    error ??= $"Invalid AssemblyId count {count} in XmlnsProperty record.";
                    return false;
                }

                var asmIds = new short[count];
                for (var i = 0; i < count; i++)
                    asmIds[i] = ReadInt16(baml, ref offset);

                record = new BamlXmlnsPropertyRecord
                {
                    Prefix = prefix,
                    XmlNamespace = xmlNs,
                    AssemblyIds = asmIds
                };
                break;
            }
            case BamlRecordType.DefAttribute:
            {
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                record = new BamlDefAttributeRecord
                {
                    Value = value,
                    NameId = ReadInt16(baml, ref offset)
                };
                break;
            }
            case BamlRecordType.PIMapping:
            {
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var xmlNs) ||
                    !TryReadBamlString(baml, ref offset, payloadEnd, out var clrNs))
                {
                    return FailString(recordType, out error);
                }

                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                record = new BamlPIMappingRecord
                {
                    XmlNamespace = xmlNs,
                    ClrNamespace = clrNs,
                    AssemblyId = ReadInt16(baml, ref offset)
                };
                break;
            }
            case BamlRecordType.AssemblyInfo:
            {
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                var asmId = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var fullName))
                    return FailString(recordType, out error);
                record = new BamlAssemblyInfoRecord { AssemblyId = asmId, AssemblyFullName = fullName };
                break;
            }
            case BamlRecordType.TypeInfo:
            {
                if (!HasBytes(baml, offset, 4, payloadEnd, recordType, out error)) return false;
                var typeId = ReadInt16(baml, ref offset);
                var asmIdAndFlags = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var typeFullName))
                    return FailString(recordType, out error);
                record = new BamlTypeInfoRecord
                {
                    TypeId = typeId,
                    AssemblyIdAndFlags = asmIdAndFlags,
                    TypeFullName = typeFullName
                };
                break;
            }
            case BamlRecordType.TypeSerializerInfo:
            {
                if (!HasBytes(baml, offset, 4, payloadEnd, recordType, out error)) return false;
                var typeId = ReadInt16(baml, ref offset);
                var asmIdAndFlags = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var typeFullName))
                    return FailString(recordType, out error);
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                record = new BamlTypeSerializerInfoRecord
                {
                    TypeId = typeId,
                    AssemblyIdAndFlags = asmIdAndFlags,
                    TypeFullName = typeFullName,
                    SerializerTypeId = ReadInt16(baml, ref offset)
                };
                break;
            }
            case BamlRecordType.AttributeInfo:
            {
                if (!HasBytes(baml, offset, 5, payloadEnd, recordType, out error)) return false;
                var attrId = ReadInt16(baml, ref offset);
                var ownerTypeId = ReadInt16(baml, ref offset);
                var usage = baml[offset++];
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var name))
                    return FailString(recordType, out error);
                record = new BamlAttributeInfoRecord
                {
                    AttributeId = attrId,
                    OwnerTypeId = ownerTypeId,
                    AttributeUsage = usage,
                    Name = name
                };
                break;
            }
            case BamlRecordType.StringInfo:
            {
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                var strId = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                record = new BamlStringInfoRecord { StringId = strId, Value = value };
                break;
            }
            case BamlRecordType.PropertyWithConverter:
            {
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                var attrId = ReadInt16(baml, ref offset);
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                record = new BamlPropertyWithConverterRecord
                {
                    AttributeId = attrId,
                    Value = value,
                    ConverterTypeId = ReadInt16(baml, ref offset)
                };
                break;
            }
            case BamlRecordType.DefAttributeKeyString:
            {
                if (!HasBytes(baml, offset, 8, payloadEnd, recordType, out error)) return false;
                record = new BamlDefAttributeKeyStringRecord
                {
                    ValueId = ReadInt16(baml, ref offset),
                    ValuePosition = ReadInt32(baml, ref offset),
                    Shared = baml[offset++] != 0,
                    SharedSet = baml[offset++] != 0
                };
                break;
            }
            case BamlRecordType.TextWithId:
            {
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                record = new BamlTextWithIdRecord { ValueId = ReadInt16(baml, ref offset) };
                break;
            }
            case BamlRecordType.PresentationOptionsAttribute:
            {
                if (!TryReadBamlString(baml, ref offset, payloadEnd, out var value))
                    return FailString(recordType, out error);
                if (!HasBytes(baml, offset, 2, payloadEnd, recordType, out error)) return false;
                record = new BamlPresentationOptionsAttributeRecord
                {
                    Value = value,
                    NameId = ReadInt16(baml, ref offset)
                };
                break;
            }
        }

        if (offset != payloadEnd)
        {
            error = $"Unexpected trailing payload bytes in framed BAML record {recordType}.";
            return false;
        }

        return true;
    }

    private static bool ResolveDeferredBlocks(
        BamlDocument doc,
        Dictionary<int, int> offsetToIndex,
        int streamLength,
        out string? error)
    {
        error = null;

        for (var i = 0; i < doc.Records.Count; i++)
        {
            if (doc.Records[i] is not BamlDeferableContentStartRecord defer)
                continue;

            if (defer.ContentSize < 0)
            {
                error = $"Negative DeferableContentStart.ContentSize ({defer.ContentSize}).";
                return false;
            }

            var endOffset = defer.OriginalEndOffset + defer.ContentSize;
            int endBoundaryIndex;
            if (offsetToIndex.TryGetValue(endOffset, out var matchedIndex) && matchedIndex > i)
            {
                endBoundaryIndex = matchedIndex;
                defer.EndBoundaryRecord = doc.Records[matchedIndex];
            }
            else if (endOffset == streamLength)
            {
                endBoundaryIndex = doc.Records.Count;
                defer.EndBoundaryIsDocumentEnd = true;
            }
            else
            {
                error = $"DeferableContentStart end offset {endOffset} does not align with a record boundary.";
                return false;
            }

            var keyElementDepth = 0;
            var staticResourceDepth = 0;
            var lastKeyRecordIndex = -1;
            var firstNonTableAfterKeys = -1;

            for (var j = i + 1; j < endBoundaryIndex; j++)
            {
                var r = doc.Records[j];

                if (keyElementDepth > 0)
                {
                    if (r is BamlKeyElementStartRecord)
                    {
                        keyElementDepth++;
                    }
                    else if (r is BamlKeyElementEndRecord)
                    {
                        keyElementDepth--;
                        if (keyElementDepth == 0)
                            lastKeyRecordIndex = j;
                    }
                    else if (r is BamlStaticResourceStartRecord)
                    {
                        staticResourceDepth++;
                    }
                    else if (r is BamlStaticResourceEndRecord)
                    {
                        if (staticResourceDepth == 0)
                        {
                            error = "Unbalanced StaticResourceEnd inside KeyElementStart block.";
                            return false;
                        }

                        staticResourceDepth--;
                    }

                    continue;
                }

                if (staticResourceDepth > 0)
                {
                    if (r is BamlStaticResourceStartRecord)
                    {
                        staticResourceDepth++;
                    }
                    else if (r is BamlStaticResourceEndRecord)
                    {
                        staticResourceDepth--;
                        if (staticResourceDepth == 0)
                            lastKeyRecordIndex = j;
                    }

                    continue;
                }

                if (r is BamlStaticResourceStartRecord)
                {
                    staticResourceDepth++;
                    continue;
                }

                if (r is BamlOptimizedStaticResourceRecord)
                {
                    lastKeyRecordIndex = j;
                    continue;
                }

                if (r is BamlDefAttributeKeyStringRecord or BamlDefAttributeKeyTypeRecord)
                {
                    var key = (IBamlDictionaryKeyRecord)r;
                    if (key.ValuePosition < 0)
                    {
                        error = $"Negative dictionary key ValuePosition ({key.ValuePosition}).";
                        return false;
                    }

                    defer.Keys.Add(key);
                    lastKeyRecordIndex = j;
                    continue;
                }

                if (r is BamlKeyElementStartRecord keyElem)
                {
                    if (keyElem.ValuePosition < 0)
                    {
                        error = $"Negative KeyElementStart ValuePosition ({keyElem.ValuePosition}).";
                        return false;
                    }

                    defer.Keys.Add(keyElem);
                    keyElementDepth++;
                    continue;
                }

                if (IsAllowedTableOrDebugRecord(r.RecordType))
                {
                    continue;
                }

                firstNonTableAfterKeys = j;
                break;
            }

            if (keyElementDepth != 0)
            {
                error = "Unbalanced KeyElementStart/KeyElementEnd inside DeferableContentStart block.";
                return false;
            }

            if (staticResourceDepth != 0)
            {
                error = "Unbalanced StaticResourceStart/StaticResourceEnd inside DeferableContentStart block.";
                return false;
            }

            if (defer.Keys.Count == 0)
                continue;

            var minCandidate = lastKeyRecordIndex + 1;
            var maxCandidate = firstNonTableAfterKeys >= minCandidate ? firstNonTableAfterKeys : minCandidate;
            var resolved = false;

            for (var candidate = minCandidate; candidate <= maxCandidate && candidate < endBoundaryIndex; candidate++)
            {
                var valuesStartOffset = doc.Records[candidate].OriginalOffset;
                var allAligned = true;

                foreach (var key in defer.Keys)
                {
                    var targetOffset = valuesStartOffset + key.ValuePosition;
                    if (!offsetToIndex.TryGetValue(targetOffset, out var targetIndex) ||
                        targetIndex < candidate ||
                        targetIndex >= endBoundaryIndex)
                    {
                        allAligned = false;
                        break;
                    }
                }

                if (!allAligned)
                    continue;

                defer.ValuesStartRecord = doc.Records[candidate];
                foreach (var key in defer.Keys)
                {
                    var targetIndex = offsetToIndex[valuesStartOffset + key.ValuePosition];
                    key.TargetValueRecord = doc.Records[targetIndex];
                }

                resolved = true;
                break;
            }

            if (!resolved)
            {
                error = "Dictionary key ValuePosition does not align with a record boundary inside DeferableContentStart block.";
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedTableOrDebugRecord(BamlRecordType recordType) => recordType is
        BamlRecordType.XmlnsProperty or
        BamlRecordType.PIMapping or
        BamlRecordType.AssemblyInfo or
        BamlRecordType.TypeInfo or
        BamlRecordType.TypeSerializerInfo or
        BamlRecordType.AttributeInfo or
        BamlRecordType.StringInfo or
        BamlRecordType.LineNumberAndPosition or
        BamlRecordType.LinePosition;

    internal static int ComputeVariableRecordTotalSize(int payloadLength)
    {
        var sizeLen = SizeOf7BitEncodedInt(payloadLength);
        var total = sizeLen + payloadLength;
        while (SizeOf7BitEncodedInt(total) != sizeLen)
        {
            sizeLen = SizeOf7BitEncodedInt(total);
            total = sizeLen + payloadLength;
        }

        return total;
    }

    internal static int SizeOf7BitEncodedInt(int value)
    {
        var count = 1;
        var v = (uint)value;
        while (v >= 0x80)
        {
            v >>= 7;
            count++;
        }

        return count;
    }

    internal static void Write7BitEncodedInt(Stream stream, int value)
    {
        var v = (uint)value;
        while (v >= 0x80)
        {
            stream.WriteByte((byte)(v | 0x80));
            v >>= 7;
        }

        stream.WriteByte((byte)v);
    }

    internal static bool TryRead7BitEncodedInt(ReadOnlySpan<byte> data, ref int offset, int end, out int value)
    {
        uint result = 0;
        var shift = 0;

        while (true)
        {
            if (offset >= end || shift >= 35)
            {
                value = 0;
                return false;
            }

            var b = data[offset++];
            if (shift == 28 && (b & 0xF0) != 0)
            {
                value = 0;
                return false;
            }

            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                value = (int)result;
                return value >= 0;
            }

            shift += 7;
        }
    }

    internal static bool TryReadBamlString(ReadOnlySpan<byte> data, ref int offset, int end, out string value)
    {
        value = string.Empty;
        if (!TryRead7BitEncodedInt(data, ref offset, end, out var byteLength))
            return false;

        if (byteLength < 0 || byteLength > end - offset)
            return false;

        if (byteLength == 0)
            return true;

        value = Encoding.UTF8.GetString(data.Slice(offset, byteLength));
        offset += byteLength;
        return true;
    }

    internal static void WriteBamlString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Write7BitEncodedInt(stream, bytes.Length);
        if (bytes.Length > 0)
            stream.Write(bytes);
    }

    internal static void WriteInt16(Stream stream, short value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(buf, value);
        stream.Write(buf);
    }

    internal static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static short ReadInt16(ReadOnlySpan<byte> data, ref int offset)
    {
        var value = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        return value;
    }

    private static int ReadInt32(ReadOnlySpan<byte> data, ref int offset)
    {
        var value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }

    private static bool HasBytes(ReadOnlySpan<byte> data, int offset, int count, BamlRecordType recordType, out string? error) =>
        HasBytes(data, offset, count, data.Length, recordType, out error);

    private static bool HasBytes(ReadOnlySpan<byte> data, int offset, int count, int end, BamlRecordType recordType, out string? error)
    {
        if (count < 0 || count > end - offset)
        {
            error = $"Truncated BAML record {recordType} at offset {offset} (needed {count} bytes).";
            return false;
        }

        error = null;
        return true;
    }

    private static bool FailString(BamlRecordType recordType, out string? error)
    {
        error = $"Invalid or truncated string field in BAML record {recordType}.";
        return false;
    }
}
