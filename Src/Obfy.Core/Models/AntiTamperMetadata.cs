using dnlib.DotNet;

namespace Obfy.Core.Models;

/// <summary>
/// Per-run metadata for an injected anti-tamper protection instance. Presence on the pipeline
/// context tells the assembly writer to patch the integrity-hash blob after the module is written,
/// resolving <see cref="BlobField"/> by metadata/RVA and verifying its per-build <see cref="Marker"/>.
/// Null on the context means anti-tamper did not run.
/// </summary>
public sealed class AntiTamperMetadata
{
    public const int MagicSize = 16;
    public const int IlMagicSize = 16;
    public const int IlHashSize = 32;
    public const int IlBlobSize = IlMagicSize + IlHashSize;
    public const int IlBridgeOffset = IlMagicSize + IlHashSize;
    public const int IlBridgeBlobSize = IlBridgeOffset + 32;
    public const int HostDigestSize = 32;
    public const int HostBlobSize = MagicSize + HostDigestSize;

    internal AntiTamperMetadata(
        FieldDef? blobField,
        byte[]? marker,
        bool isIntegrityBridge,
        IReadOnlyList<MethodDef>? inMemoryIlMethods = null,
        byte[]? ilHashMagic = null,
        FieldDef? ilBlobField = null)
    {
        if (marker is not null && marker.Length != MagicSize)
            throw new ArgumentException($"Anti-tamper marker must be {MagicSize} bytes.", nameof(marker));

        var methods = inMemoryIlMethods ?? Array.Empty<MethodDef>();
        var ilMagic = ilHashMagic ?? Array.Empty<byte>();
        if ((methods.Count > 0 || ilMagic.Length > 0) && ilMagic.Length != IlMagicSize)
            throw new ArgumentException($"IL hash magic must be {IlMagicSize} bytes.", nameof(ilHashMagic));

        BlobField = blobField;
        Marker = marker;
        IsIntegrityBridge = isIntegrityBridge;
        InMemoryIlMethods = methods;
        IlHashMagic = ilMagic;
        IlBlobField = ilBlobField;
    }

    /// <summary>
    /// The injected <c>&lt;AntiTamperBlob&gt;._blob</c> <c>HasFieldRVA</c> field (subject to in-place
    /// symbol renaming prior to PE write).
    /// </summary>
    public FieldDef? BlobField { get; }

    /// <summary>
    /// Per-build 16-byte CSPRNG marker stored at bytes <c>[0..16)</c> of <see cref="BlobField"/>.
    /// </summary>
    public byte[]? Marker { get; }

    /// <summary>
    /// Whether the injected blob includes the 32-byte integrity-bound bridge secret (<c>80</c> bytes total
    /// instead of <c>48</c>).
    /// </summary>
    public bool IsIntegrityBridge { get; }

    /// <summary>
    /// Methods whose raw IL bytes are verified in memory by <c>&lt;AntiTamper&gt;::VerifyInMemoryIl</c>.
    /// Empty when in-memory IL hashing is disabled.
    /// </summary>
    public IReadOnlyList<MethodDef> InMemoryIlMethods { get; }

    /// <summary>
    /// Per-build 16-byte marker preceding the 32-byte expected IL SHA-256 digest in <c>_ilBlob</c>.
    /// Empty when in-memory IL hashing is disabled.
    /// </summary>
    internal byte[] IlHashMagic { get; }

    /// <summary>
    /// The injected <c>_ilBlob</c> <c>HasFieldRVA</c> field when <see cref="InMemoryIlMethods"/> is non-empty.
    /// </summary>
    internal FieldDef? IlBlobField { get; }
}
