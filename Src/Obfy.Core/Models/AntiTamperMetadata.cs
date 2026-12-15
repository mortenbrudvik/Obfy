using dnlib.DotNet;

namespace Obfy.Core.Models;

/// <summary>
/// Marker that the anti-tamper type was injected. Presence on the pipeline context tells the
/// assembly writer to patch the integrity-hash blob after the module is written. Patching locates
/// the hash slot by a magic byte sequence in the PE image, not by a metadata token.
/// Null on the context means anti-tamper did not run.
/// </summary>
public sealed class AntiTamperMetadata
{
    public const int IlMagicSize = 16;
    public const int IlHashSize = 32;
    public const int IlBlobSize = IlMagicSize + IlHashSize;

    /// <summary>
    /// Singleton used whenever the anti-tamper type has been injected without in-memory IL hashing.
    /// </summary>
    public static AntiTamperMetadata Injected { get; } = new();

    private AntiTamperMetadata()
    {
        InMemoryIlMethods = Array.Empty<MethodDef>();
        IlHashMagic = Array.Empty<byte>();
    }

    internal AntiTamperMetadata(IReadOnlyList<MethodDef> inMemoryIlMethods, byte[] ilHashMagic)
    {
        ArgumentNullException.ThrowIfNull(inMemoryIlMethods);
        ArgumentNullException.ThrowIfNull(ilHashMagic);
        if (ilHashMagic.Length != IlMagicSize)
            throw new ArgumentException($"IL hash magic must be {IlMagicSize} bytes.", nameof(ilHashMagic));

        InMemoryIlMethods = inMemoryIlMethods;
        IlHashMagic = ilHashMagic;
    }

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
}
