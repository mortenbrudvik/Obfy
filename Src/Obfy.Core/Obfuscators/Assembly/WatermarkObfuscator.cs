using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Writes a customer/build identifier as an assembly-level custom attribute or, when
/// <see cref="WatermarkSettings.Steganographic"/> is enabled, as an Encrypt-then-MAC
/// (HMAC-SHA256 over masked header + ciphertext) salted-stream payload embedded in an opaque
/// <c>HasFieldRVA</c> static field.
/// Enable with <c>watermark.enabled</c> and a non-whitespace <c>watermark.id</c>.
/// In plaintext mode, the type <c>Obfy.Runtime.WatermarkAttribute</c> is pinned against renaming;
/// in steganographic mode, no <c>WatermarkAttribute</c> is emitted and the holder type is placed in
/// the global namespace and registered with <see cref="RuntimeHelperOptions.Default"/> so symbol
/// renaming renames it while leaving re-obfuscation allowed.
/// </summary>
public class WatermarkObfuscator : IObfuscator
{
    public const string AttributeTypeName = ObfuscatorHelpers.PinnedAttributeNames.Watermark;
    public const string AttributeNamespace = ObfuscatorHelpers.PinnedAttributeNames.WatermarkNamespace;
    public const string IdFieldName = "Id";

    private const int MagicLength = 4;
    private const int SaltLength = 8;
    private const int LengthFieldBytes = 2;
    private const int HmacLength = 32;
    private const int MinStegBlobLength = MagicLength + SaltLength + LengthFieldBytes + 1 + HmacLength;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] StegMagic = DecodeBytes(
        0x3D, 19,
        [
            unchecked((byte)(0x57 ^ (byte)(0x3D + 0 * 19))),
            unchecked((byte)(0x4D ^ (byte)(0x3D + 1 * 19))),
            unchecked((byte)(0xA3 ^ (byte)(0x3D + 2 * 19))),
            unchecked((byte)(0x19 ^ (byte)(0x3D + 3 * 19)))
        ]);
    private static readonly byte[] StegPepper = DecodeBytes(
        0x71, 23,
        [
            0x2B, 0x19, 0xE2, 0x4A, 0x8F, 0x13, 0xC4, 0x9E,
            0x55, 0xA1, 0x37, 0xD8, 0x62, 0x0F, 0xB9, 0x74,
            0x91, 0x2E, 0xC6, 0x5B, 0x80, 0x43, 0xF1, 0x1A,
            0x6D, 0xB4, 0x08, 0xE7, 0x39, 0x9C, 0x52, 0xAF
        ]);

    private readonly ILogger<WatermarkObfuscator> _logger;

    public WatermarkObfuscator(ILogger<WatermarkObfuscator> logger)
    {
        _logger = logger;
    }

    public string Name => "Watermark";

    public int Priority => (int)ObfuscationPhase.Watermark;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) =>
        settings.Watermark.Enabled && !string.IsNullOrWhiteSpace(settings.Watermark.Id);

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var module = context.RequireModule();
        var id = context.Settings.Watermark.Id.Trim();
        var stats = new ObfuscationStatistics();

        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                const string error = "Watermark is enabled but no id was specified.";
                _logger.LogError(error);
                return Task.FromResult(ObfuscationResult.Failed(error));
            }

            if (context.Settings.Watermark.Steganographic)
            {
                return Task.FromResult(EmbedSteganographicWatermark(context, module, id, stats));
            }

            var assembly = module.Assembly ?? throw new InvalidOperationException("Module has no assembly.");
            const string attributeFullName = $"{AttributeNamespace}.{AttributeTypeName}";
            var existingType = module.Find(attributeFullName, isReflectionName: false)
                ?? module.Types.FirstOrDefault(t =>
                    string.Equals(t.Namespace?.String, AttributeNamespace, StringComparison.Ordinal) &&
                    string.Equals(t.Name?.String, AttributeTypeName, StringComparison.Ordinal));
            if (existingType != null)
                RuntimeInjection.Register(context, existingType, RuntimeHelperOptions.Pinned);

            var existing = assembly.CustomAttributes
                .FirstOrDefault(a => string.Equals(a.TypeFullName, attributeFullName, StringComparison.Ordinal));
            if (existing != null)
            {
                var existingId = existing.ConstructorArguments.Count > 0
                    ? existing.ConstructorArguments[0].Value?.ToString()
                    : null;
                if (string.Equals(existingId, id, StringComparison.Ordinal))
                {
                    var sameWarning = $"Watermark already present ('{id}'); left unchanged.";
                    context.Warnings.Add(sameWarning);
                    _logger.LogInformation("{Warning}", sameWarning);
                    return Task.FromResult(ObfuscationResult.Successful(stats));
                }

                assembly.CustomAttributes.Remove(existing);
                var replacement = new CustomAttribute(existing.Constructor);
                replacement.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.String, id));
                assembly.CustomAttributes.Add(replacement);
                stats.ProtectionsApplied = 1;
                var warning =
                    $"Watermark requested id '{id}' but assembly already has WatermarkAttribute('{existingId ?? "<missing>"}'); replaced with '{id}'.";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            MethodDef ctor;
            if (existingType != null)
            {
                ctor = FindStringConstructor(existingType)
                    ?? throw new InvalidOperationException(
                        $"Watermark type {existingType.FullName} already exists without a (string) constructor.");
                var warning = $"Watermark type {existingType.FullName} already exists; reusing it.";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
            }
            else
            {
                var attrType = new TypeDefUser(
                    AttributeNamespace,
                    AttributeTypeName,
                    FrameworkReferences.Type(module, "System", "Attribute"))
                {
                    Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit
                };
                var idField = new FieldDefUser(
                    IdFieldName,
                    new FieldSig(module.CorLibTypes.String),
                    FieldAttributes.Public);
                attrType.Fields.Add(idField);

                ctor = new MethodDefUser(
                    ".ctor",
                    MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String),
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
                ctor.Body = new CilBody();
                ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Call,
                    new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void),
                        FrameworkReferences.Type(module, "System", "Attribute"))));
                ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Stfld, idField));
                ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                ctor.Body.UpdateInstructionOffsets();
                attrType.Methods.Add(ctor);
                RuntimeInjection.AddType(context, attrType, RuntimeHelperOptions.Pinned);
            }

            var attr = new CustomAttribute(ctor);
            attr.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.String, id));
            assembly.CustomAttributes.Add(attr);

            stats.ProtectionsApplied = 1;
            _logger.LogInformation("Embedded watermark");
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Watermark injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Watermark injection failed: {ex.Message}", ex));
        }
    }

    /// <summary>
    /// Scans <paramref name="module"/> for an embedded steganographic watermark inside <c>HasFieldRVA</c>
    /// static fields, verifies its 32-byte HMAC-SHA256 tag, and recovers the watermark identifier.
    /// </summary>
    public static bool TryReadSteganographicWatermark(ModuleDef module, out string? id)
    {
        ArgumentNullException.ThrowIfNull(module);
        return TryFindSteganographicField(module, out _, out id);
    }

    /// <summary>
    /// Loads the assembly at <paramref name="assemblyPath"/>, scans <c>HasFieldRVA</c> static fields
    /// for an embedded steganographic watermark, verifies its 32-byte HMAC-SHA256 tag, and recovers
    /// the watermark identifier.
    /// </summary>
    public static bool TryReadSteganographicWatermark(string assemblyPath, out string? id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        var bytes = File.ReadAllBytes(assemblyPath);
        using var module = ModuleDefMD.Load(bytes);
        return TryReadSteganographicWatermark(module, out id);
    }

    private ObfuscationResult EmbedSteganographicWatermark(
        PipelineContext context,
        ModuleDef module,
        string id,
        ObfuscationStatistics stats)
    {
        if (TryFindSteganographicField(module, out var existingField, out var existingId))
        {
            if (existingField?.DeclaringType is { } ownerType &&
                !context.InjectedHelperMap.ContainsKey(ownerType))
            {
                RuntimeInjection.Register(context, ownerType, RuntimeHelperOptions.Default);
            }

            if (string.Equals(existingId, id, StringComparison.Ordinal))
            {
                const string sameWarning = "Steganographic watermark already present; left unchanged.";
                context.Warnings.Add(sameWarning);
                _logger.LogInformation("{Warning}", sameWarning);
                return ObfuscationResult.Successful(stats);
            }

            var updatedPayload = BuildSteganographicPayload(id);
            existingField!.InitialValue = updatedPayload;
            if (existingField.FieldType?.RemovePinnedAndModifiers() is TypeDefOrRefSig tdor &&
                (tdor.TypeDefOrRef as TypeDef ?? tdor.TypeDefOrRef?.ResolveTypeDef()) is { } structDef &&
                structDef.ClassLayout is not null)
            {
                structDef.ClassLayout = new ClassLayoutUser(1, (uint)updatedPayload.Length);
            }

            stats.ProtectionsApplied = 1;
            const string replacedWarning = "Replaced existing steganographic watermark.";
            context.Warnings.Add(replacedWarning);
            _logger.LogWarning("{Warning}", replacedWarning);
            return ObfuscationResult.Successful(stats);
        }

        var payload = BuildSteganographicPayload(id);
        var holderName = PickAvailableHelperTypeName(module);
        var holderType = new TypeDefUser(
            string.Empty,
            holderName,
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract | TypeAttributes.BeforeFieldInit
        };

        var blobType = new TypeDefUser(
            string.Empty,
            "<Payload>",
            FrameworkReferences.Type(module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            ClassLayout = new ClassLayoutUser(1, (uint)payload.Length)
        };
        holderType.NestedTypes.Add(blobType);

        var dataField = new FieldDefUser(
            "_data",
            new FieldSig(new ValueTypeSig(blobType)),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = payload
        };
        holderType.Fields.Add(dataField);

        RuntimeInjection.AddType(context, holderType, RuntimeHelperOptions.Default);

        stats.ProtectionsApplied = 1;
        _logger.LogInformation("Embedded steganographic watermark");
        return ObfuscationResult.Successful(stats);
    }

    private static string PickAvailableHelperTypeName(ModuleDef module)
    {
        const string baseName = "<StaticData>";
        var candidate = baseName;
        var suffix = 0;
        while (module.Types.Any(t =>
                   string.IsNullOrEmpty(t.Namespace?.String) &&
                   string.Equals(t.Name?.String, candidate, StringComparison.Ordinal)))
        {
            suffix++;
            candidate = $"{baseName}{suffix}";
        }

        return candidate;
    }

    private static bool TryFindSteganographicField(ModuleDef module, out FieldDef? field, out string? id)
    {
        foreach (var type in module.GetTypes())
        {
            foreach (var candidate in type.Fields)
            {
                if (!candidate.IsStatic || !candidate.HasFieldRVA)
                    continue;
                if (candidate.InitialValue is not { Length: >= MinStegBlobLength } raw)
                    continue;
                if (TryDecodeSteganographicPayload(raw, out id))
                {
                    field = candidate;
                    return true;
                }
            }
        }

        field = null;
        id = null;
        return false;
    }

    internal static byte[] BuildSteganographicPayload(string id)
    {
        var utf8 = Encoding.UTF8.GetBytes(id);
        if (utf8.Length == 0 || utf8.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(id), "Watermark id UTF-8 length must be between 1 and 65535 bytes.");

        Span<byte> salt = stackalloc byte[SaltLength];
        RandomNumberGenerator.Fill(salt);
        Span<byte> encKey = stackalloc byte[32];
        Span<byte> macKey = stackalloc byte[32];
        byte[]? encrypted = null;

        try
        {
            DeriveStegKey(salt, "enc"u8, encKey);
            DeriveStegKey(salt, "mac"u8, macKey);

            encrypted = ApplyKeystream(encKey, salt, utf8);

            Span<byte> lenBytes = stackalloc byte[LengthFieldBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(lenBytes, (ushort)utf8.Length);

            var macInputLen = MagicLength + SaltLength + LengthFieldBytes + encrypted.Length;
            var blob = new byte[macInputLen + HmacLength];
            for (var i = 0; i < MagicLength; i++)
                blob[i] = (byte)(StegMagic[i] ^ salt[i]);
            salt.CopyTo(blob.AsSpan(MagicLength, SaltLength));
            blob[MagicLength + SaltLength] = (byte)(lenBytes[0] ^ salt[4]);
            blob[MagicLength + SaltLength + 1] = (byte)(lenBytes[1] ^ salt[5]);
            Buffer.BlockCopy(encrypted, 0, blob, MagicLength + SaltLength + LengthFieldBytes, encrypted.Length);

            HMACSHA256.HashData(macKey, blob.AsSpan(0, macInputLen), blob.AsSpan(macInputLen, HmacLength));
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(encKey);
            CryptographicOperations.ZeroMemory(macKey);
            if (encrypted is not null)
                CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    internal static bool TryDecodeSteganographicPayload(ReadOnlySpan<byte> blob, out string? id)
    {
        id = null;
        if (blob.Length < MinStegBlobLength)
            return false;

        var salt = blob.Slice(MagicLength, SaltLength);
        for (var i = 0; i < MagicLength; i++)
        {
            if ((byte)(blob[i] ^ salt[i]) != StegMagic[i])
                return false;
        }

        Span<byte> lenBytes = stackalloc byte[LengthFieldBytes];
        lenBytes[0] = (byte)(blob[MagicLength + SaltLength] ^ salt[4]);
        lenBytes[1] = (byte)(blob[MagicLength + SaltLength + 1] ^ salt[5]);
        var utf8Len = BinaryPrimitives.ReadUInt16LittleEndian(lenBytes);
        var macInputLen = MagicLength + SaltLength + LengthFieldBytes + utf8Len;
        if (utf8Len == 0 || macInputLen + HmacLength != blob.Length)
            return false;

        Span<byte> macKey = stackalloc byte[32];
        Span<byte> expectedHmac = stackalloc byte[HmacLength];
        Span<byte> encKey = stackalloc byte[32];
        byte[]? decrypted = null;
        try
        {
            DeriveStegKey(salt, "mac"u8, macKey);
            HMACSHA256.HashData(macKey, blob.Slice(0, macInputLen), expectedHmac);
            var actualHmac = blob.Slice(macInputLen, HmacLength);
            if (!CryptographicOperations.FixedTimeEquals(expectedHmac, actualHmac))
                return false;

            DeriveStegKey(salt, "enc"u8, encKey);
            var encrypted = blob.Slice(MagicLength + SaltLength + LengthFieldBytes, utf8Len);
            decrypted = ApplyKeystream(encKey, salt, encrypted);

            try
            {
                var decoded = StrictUtf8.GetString(decrypted);
                if (string.IsNullOrWhiteSpace(decoded))
                    return false;
                id = decoded;
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macKey);
            CryptographicOperations.ZeroMemory(expectedHmac);
            CryptographicOperations.ZeroMemory(encKey);
            if (decrypted is not null)
                CryptographicOperations.ZeroMemory(decrypted);
        }
    }

    private static void DeriveStegKey(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> domain, Span<byte> destination)
    {
        Span<byte> input = stackalloc byte[salt.Length + domain.Length + StegPepper.Length];
        try
        {
            salt.CopyTo(input);
            domain.CopyTo(input.Slice(salt.Length));
            StegPepper.CopyTo(input.Slice(salt.Length + domain.Length));
            SHA256.HashData(input, destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    private static byte[] ApplyKeystream(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> input)
    {
        var output = new byte[input.Length];
        var blockInput = new byte[key.Length + salt.Length + 4];
        key.CopyTo(blockInput.AsSpan(0, key.Length));
        salt.CopyTo(blockInput.AsSpan(key.Length, salt.Length));
        Span<byte> block = stackalloc byte[32];

        try
        {
            var offset = 0;
            var counter = 0;
            while (offset < input.Length)
            {
                BinaryPrimitives.WriteInt32LittleEndian(blockInput.AsSpan(key.Length + salt.Length, 4), counter++);
                SHA256.HashData(blockInput, block);
                var take = Math.Min(32, input.Length - offset);
                for (var i = 0; i < take; i++)
                    output[offset + i] = (byte)(input[offset + i] ^ block[i]);
                offset += take;
            }

            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blockInput);
            CryptographicOperations.ZeroMemory(block);
        }
    }

    private static byte[] DecodeBytes(byte mask, byte step, ReadOnlySpan<byte> encoded)
    {
        var result = new byte[encoded.Length];
        for (var i = 0; i < encoded.Length; i++)
            result[i] = (byte)(encoded[i] ^ (byte)(mask + i * step));
        return result;
    }

    private static MethodDef? FindStringConstructor(TypeDef type) =>
        type.Methods.FirstOrDefault(m =>
            m.IsInstanceConstructor &&
            m.MethodSig is { HasThis: true, Params.Count: 1 } sig &&
            sig.Params[0].RemovePinnedAndModifiers().ElementType == ElementType.String);
}
