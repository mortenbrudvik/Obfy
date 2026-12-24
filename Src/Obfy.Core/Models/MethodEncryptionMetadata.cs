using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;

namespace Obfy.Core.Models;

/// <summary>
/// One method body to encrypt in the PE, carrying both its v2 CSPRNG 8-byte stream-cipher nonce
/// and a non-zero legacy v1 byte key for compatibility.
/// </summary>
public readonly struct EncryptedMethodBody
{
    public EncryptedMethodBody(MethodDef method, byte key)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (key == 0)
            throw new ArgumentOutOfRangeException(nameof(key), "XOR key must be non-zero.");
        Method = method;
        Key = key;
        NonceLo = key;
        NonceHi = 0;
    }

    public EncryptedMethodBody(MethodDef method, uint nonceLo, uint nonceHi, byte legacyKey = 1)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (nonceLo == 0 && nonceHi == 0)
            throw new ArgumentOutOfRangeException(nameof(nonceLo), "Stream cipher nonce must be non-zero.");
        Method = method;
        NonceLo = nonceLo;
        NonceHi = nonceHi;
        Key = legacyKey == 0 ? (byte)1 : legacyKey;
    }

    public MethodDef Method { get; }
    public byte Key { get; }
    public uint NonceLo { get; }
    public uint NonceHi { get; }
}

/// <summary>
/// Contiguous range of encrypted entries belonging to one declaring type in lazy mode.
/// </summary>
public readonly record struct MethodEncryptionGroup(int StartIndex, int Count, int GroupId);

/// <summary>
/// Per-method descriptor emitted into the native host's <c>OJT1</c> JIT-hook table after PE encryption.
/// </summary>
internal sealed record JitHookMethodRecord(uint IlSize, byte[] CipherSha256, uint NonceLo, uint NonceHi);

/// <summary>
/// Per-build CSPRNG parameters for v2 method-body encryption so no two builds share a blob
/// marker, entry-table stream nonces, or 32-byte master-key mask.
/// </summary>
internal sealed class MethodEncryptionBuildParams
{
    private readonly byte[] _magic;
    private readonly byte[] _keyMask;

    private MethodEncryptionBuildParams(byte[] magic, uint tableNonceLo, uint tableNonceHi, byte[] keyMask)
    {
        _magic = magic;
        TableNonceLo = tableNonceLo;
        TableNonceHi = tableNonceHi;
        _keyMask = keyMask;
    }

    public ReadOnlySpan<byte> Magic => _magic;
    public uint TableNonceLo { get; }
    public uint TableNonceHi { get; }
    public ReadOnlySpan<byte> KeyMask => _keyMask;

    public byte[] GetMagicCopy() => (byte[])_magic.Clone();
    public byte[] GetKeyMaskCopy() => (byte[])_keyMask.Clone();

    public static MethodEncryptionBuildParams Create()
    {
        var magic = new byte[MethodEncryptionMetadata.MagicLength];
        do
        {
            RandomNumberGenerator.Fill(magic);
        }
        while ((magic[0] == 0x4D && magic[1] == 0x5A) ||
               (magic[0] == 0x4F && magic[1] == 0x4D && magic[2] == 0x33 && magic[3] == 0x01) ||
               magic.AsSpan().SequenceEqual(MethodEncryptionMetadata.Magic));

        Span<byte> nonceBuf = stackalloc byte[8];
        uint nonceLo;
        uint nonceHi;
        do
        {
            RandomNumberGenerator.Fill(nonceBuf);
            nonceLo = BinaryPrimitives.ReadUInt32LittleEndian(nonceBuf[..4]);
            nonceHi = BinaryPrimitives.ReadUInt32LittleEndian(nonceBuf[4..]);
        }
        while (nonceLo == 0 && nonceHi == 0);

        var keyMask = RandomNumberGenerator.GetBytes(MethodEncryptionMetadata.MasterKeySize);
        return new MethodEncryptionBuildParams(magic, nonceLo, nonceHi, keyMask);
    }

    public void Clear()
    {
        CryptographicOperations.ZeroMemory(_magic);
        CryptographicOperations.ZeroMemory(_keyMask);
    }
}

/// <summary>
/// Method-body encryption state: methods to encrypt in the PE after RVAs are assigned,
/// plus the magic blob (v2 stream cipher or legacy v1) the runtime decryptor reads.
/// </summary>
public sealed class MethodEncryptionMetadata
{
    public const int MagicLength = 16;
    public const int HeaderBytes = 8;
    public const int EntryBytes = 16;
    public const int KeyOffset = 12;

    public const int FormatVersion = 2;
    public const int V2HeaderSize = 56;
    public const int V2EntrySize = 20;
    public const int MasterKeySize = 32;
    public const int CountOffset = 16;
    public const int FormatVersionOffset = 20;
    public const int MasterKeyOffset = 24;
    public const uint TableNonceLo = 0xA5C3F19Du;
    public const uint TableNonceHi = 0x3D6E7B21u;

    private static readonly byte[] MagicBytes = BuildMagic();

    private static byte[] BuildMagic()
    {
        // Encoded with mask=0x6B, step=23 so Obfy.Core.dll does not embed the literal 16-byte marker.
        ReadOnlySpan<byte> encoded =
        [
            0xDA, 0xEC, 0xD3, 0x78, 0xC4, 0x2B, 0x68, 0x26,
            0x54, 0xDA, 0x45, 0xE4, 0x24, 0x45, 0x0B, 0xDD
        ];
        var magic = new byte[encoded.Length];
        for (var i = 0; i < encoded.Length; i++)
            magic[i] = (byte)(encoded[i] ^ (byte)(0x6B + i * 23));
        return magic;
    }

    /// <summary>
    /// Sentinel prefix of the RVA/key blob. Length is <see cref="MagicLength"/>.
    /// </summary>
    public static ReadOnlySpan<byte> Magic => MagicBytes;

    public static byte ComputeKeyMaskByte(int index) =>
        (byte)(MagicBytes[index & 15] ^ ((index * 37 + 0xA5) & 0xFF));

    public IReadOnlyList<EncryptedMethodBody> Entries { get; }

    public IReadOnlyList<MethodEncryptionGroup> Groups { get; }

    internal byte[]? MasterKey { get; }

    internal MethodEncryptionBuildParams? BuildParams { get; }

    public bool IsJitHook { get; set; }

    internal List<JitHookMethodRecord> JitEntries { get; } = new();

    public MethodEncryptionMetadata(IReadOnlyList<EncryptedMethodBody> entries)
        : this(entries, masterKey: null, groups: null, buildParams: null)
    {
    }

    public MethodEncryptionMetadata(IReadOnlyList<EncryptedMethodBody> entries, byte[]? masterKey)
        : this(entries, masterKey, groups: null, buildParams: null)
    {
    }

    public MethodEncryptionMetadata(
        IReadOnlyList<EncryptedMethodBody> entries,
        byte[]? masterKey,
        IReadOnlyList<MethodEncryptionGroup>? groups)
        : this(entries, masterKey, groups, buildParams: null)
    {
    }

    internal MethodEncryptionMetadata(
        IReadOnlyList<EncryptedMethodBody> entries,
        byte[]? masterKey,
        IReadOnlyList<MethodEncryptionGroup>? groups,
        MethodEncryptionBuildParams? buildParams)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            throw new ArgumentException("At least one method is required.", nameof(entries));
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Method is null || (entries[i].Key == 0 && entries[i].NonceLo == 0 && entries[i].NonceHi == 0))
                throw new ArgumentException("Each entry must have a method and a non-zero key or nonce.", nameof(entries));
        }

        if (masterKey is not null)
        {
            if (masterKey.Length != MasterKeySize)
                throw new ArgumentException($"Master key must be {MasterKeySize} bytes.", nameof(masterKey));
            MasterKey = new byte[MasterKeySize];
            Buffer.BlockCopy(masterKey, 0, MasterKey, 0, MasterKeySize);
        }

        Entries = entries.ToArray();
        Groups = groups is { Count: > 0 } ? groups.ToArray() : Array.Empty<MethodEncryptionGroup>();
        BuildParams = buildParams;
    }

    public void ClearMasterKey()
    {
        if (MasterKey is not null)
            CryptographicOperations.ZeroMemory(MasterKey);
        for (var i = 0; i < JitEntries.Count; i++)
        {
            if (JitEntries[i].CipherSha256 is { Length: > 0 } hash)
                CryptographicOperations.ZeroMemory(hash);
        }
        JitEntries.Clear();
    }

    public static int BlobSize(int methodCount) =>
        MagicLength + HeaderBytes + methodCount * EntryBytes;

    public static int V2BlobSize(int methodCount) =>
        V2HeaderSize + methodCount * V2EntrySize;
}
