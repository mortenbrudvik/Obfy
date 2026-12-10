using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Stream-cipher encrypts method IL and the method metadata table in the PE image. A module
/// initializer unmasks the CSPRNG master key (optionally bound to <c>&lt;AntiTamper&gt;</c>),
/// decrypts the entry table and IL bodies before JIT using <c>VirtualProtect</c>, and scrubs
/// the metadata blob and key material from memory. Windows-only; generics and NativeAOT are
/// skipped or unsupported.
/// </summary>
public class MethodEncryptionObfuscator : IObfuscator
{
    private readonly ILogger<MethodEncryptionObfuscator> _logger;

    public MethodEncryptionObfuscator(ILogger<MethodEncryptionObfuscator> logger)
    {
        _logger = logger;
    }

    public string Name => "MethodEncryption";

    public int Priority => (int)ObfuscationPhase.MethodEncryption;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) =>
        settings.Protection.MethodEncryption && RuntimeProfileGating.AllowsPeMutation(settings.RuntimeProfile);

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var stats = new ObfuscationStatistics();

        try
        {
            var targets = new List<MethodDef>();
            var genericSkipped = 0;
            var considered = 0;
            foreach (var type in module.GetTypes())
            {
                if (!RuntimeInjection.ShouldEncryptIl(context, type))
                    continue;
                if (type.IsGlobalModuleType)
                    continue;
                var isHelper = RuntimeInjection.IsInjectedHelper(context, type);
                if (!isHelper && !ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                    continue;

                foreach (var method in type.Methods)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!isHelper && !ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                        continue;
                    if (!IsEncryptCandidate(method))
                        continue;

                    considered++;
                    if (method.HasGenericParameters || method.DeclaringType.HasGenericParameters)
                    {
                        genericSkipped++;
                        context.SkippedItems.Add(SkippedItem.GenericMethodSkipped(method.FullName));
                        continue;
                    }

                    targets.Add(method);
                }
            }

            if (genericSkipped > 0 && considered > 0 && genericSkipped * 4 >= considered)
            {
                var warning =
                    $"Method encryption: skipped {genericSkipped} of {considered} candidate methods because they are generic " +
                    $"(not supported). Encrypted {targets.Count}.";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
            }

            if (targets.Count == 0)
            {
                const string unused =
                    "Method encryption was enabled but no eligible methods were encrypted.";
                context.Warnings.Add(unused);
                _logger.LogWarning("{Warning}", unused);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            const string windowsWarning =
                "Method encryption is Windows-only (kernel32!VirtualProtect). Encrypted bodies stay ciphertext if decryption fails; invoking them will crash. Not NativeAOT / IL2CPP.";
            context.Warnings.Add(windowsWarning);
            _logger.LogWarning("{Warning}", windowsWarning);

            var masterKey = RandomNumberGenerator.GetBytes(MethodEncryptionMetadata.MasterKeySize);
            try
            {
                var distinctLegacyKeys = CreateDistinctKeys(targets.Count);
                var usedNonces = new HashSet<ulong>
                {
                    ((ulong)MethodEncryptionMetadata.TableNonceHi << 32) | MethodEncryptionMetadata.TableNonceLo
                };
                var entries = new EncryptedMethodBody[targets.Count];
                Span<byte> nonceBuf = stackalloc byte[8];
                for (var i = 0; i < targets.Count; i++)
                {
                    uint nonceLo;
                    uint nonceHi;
                    ulong packedNonce;
                    do
                    {
                        RandomNumberGenerator.Fill(nonceBuf);
                        nonceLo = BinaryPrimitives.ReadUInt32LittleEndian(nonceBuf[..4]);
                        nonceHi = BinaryPrimitives.ReadUInt32LittleEndian(nonceBuf[4..]);
                        packedNonce = ((ulong)nonceHi << 32) | nonceLo;
                    }
                    while ((nonceLo == 0 && nonceHi == 0) || !usedNonces.Add(packedNonce));

                    entries[i] = new EncryptedMethodBody(targets[i], nonceLo, nonceHi, distinctLegacyKeys[i]);
                }

                // Packed payloads run MethodImageDecryptor before LoadFromStream triggers <AntiTamper>.Verify(),
                // so only bind MethodEncryption to IntegrityBridgeSecret for unpacked runs when UnmaskKey exists.
                MethodDef? bridgeUnmaskMethod = null;
                byte[]? bridgeSecret = null;
                if (!context.Settings.Packing.Enabled &&
                    context.IntegrityBridgeSecret is { Length: 32 } secret &&
                    FindAntiTamperUnmaskMethod(module) is { } unmask)
                {
                    bridgeUnmaskMethod = unmask;
                    bridgeSecret = secret;
                }

                var decryptor = InjectDecryptor(module, targets.Count, masterKey, bridgeSecret, bridgeUnmaskMethod);
                RuntimeInjection.Register(context, decryptor);
                var decrypt = decryptor.FindMethod("DecryptBodies")
                    ?? throw new InvalidOperationException("Method-encryption decryptor was not injected.");

                RuntimeInjection.AppendHelperModuleInitializerCall(context, module, decrypt);

                context.MethodEncryptionMetadata = new MethodEncryptionMetadata(entries, masterKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }

            stats.ProtectionsApplied = targets.Count;
            stats.MethodsEncrypted = targets.Count;
            _logger.LogInformation("Prepared {Count} methods for IL encryption", targets.Count);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Method encryption injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Method encryption failed: {ex.Message}", ex));
        }
    }

    private static MethodDef? FindAntiTamperUnmaskMethod(ModuleDef module)
    {
        foreach (var type in module.Types)
        {
            if (type.Namespace?.String != "Obfy.Runtime" || type.Name?.String != "<AntiTamper>")
                continue;

            var unmask = type.FindMethod("UnmaskKey");
            if (unmask is not null &&
                unmask.IsStatic &&
                unmask.MethodSig?.Params.Count == 1 &&
                unmask.MethodSig.Params[0] is SZArraySig { Next.ElementType: ElementType.U1 })
            {
                return unmask;
            }
        }

        return null;
    }

    private static bool IsEncryptCandidate(MethodDef method)
    {
        if (!method.HasBody || method.Body.Instructions.Count < 2)
            return false;
        if (method.IsAbstract || method.IsPinvokeImpl || method.IsNative || method.IsUnmanaged)
            return false;
        if (method.IsStaticConstructor)
            return false;
        return true;
    }

    /// <summary>
    /// Assigns each method a non-zero single-byte XOR key. A byte has only 255 non-zero values, so keys
    /// are pairwise distinct for at most 255 methods; beyond that they must repeat. Keys are dealt from a
    /// fresh random permutation of 1..255 per block of 255 methods: distinct inside every block, and once
    /// methods outnumber keys the reuse is spread evenly instead of piling onto a few keys.
    /// </summary>
    internal static byte[] CreateDistinctKeys(int count)
    {
        const int nonZeroKeys = 255;
        var keys = new byte[count];
        var block = new byte[nonZeroKeys];
        for (var i = 0; i < count; i++)
        {
            var slot = i % nonZeroKeys;
            if (slot == 0)
            {
                for (var k = 0; k < nonZeroKeys; k++)
                    block[k] = (byte)(k + 1);
                Random.Shared.Shuffle(block);
            }

            keys[i] = block[slot];
        }

        return keys;
    }

    private static TypeDef InjectDecryptor(
        ModuleDef module,
        int methodCount,
        byte[] masterKey,
        byte[]? bridgeSecret,
        MethodDef? bridgeUnmaskMethod)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<MethodCrypt>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        var blobType = new TypeDefUser("Obfy.Runtime", "<MethodCryptBlob>",
            FrameworkReferences.Type(module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit
        };
        var blobSize = MethodEncryptionMetadata.V2BlobSize(methodCount);
        blobType.ClassLayout = new ClassLayoutUser(1, (uint)blobSize);
        typeDef.NestedTypes.Add(blobType);

        var blob = new byte[blobSize];
        MethodEncryptionMetadata.Magic.CopyTo(blob.AsSpan(0, MethodEncryptionMetadata.MagicLength));
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(MethodEncryptionMetadata.FormatVersionOffset), MethodEncryptionMetadata.FormatVersion);
        for (var k = 0; k < MethodEncryptionMetadata.MasterKeySize; k++)
        {
            var masked = (byte)(masterKey[k] ^ MethodEncryptionMetadata.ComputeKeyMaskByte(k));
            if (bridgeSecret is not null)
                masked ^= bridgeSecret[k];
            blob[MethodEncryptionMetadata.MasterKeyOffset + k] = masked;
        }

        var blobField = new FieldDefUser(
            "_blob",
            new FieldSig(blobType.ToTypeSig()),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = blob
        };
        typeDef.Fields.Add(blobField);

        var virtualProtect = CreateVirtualProtect(module);
        var keyByte = CreateKeyByteMethod(module);
        var readUInt32 = CreateReadUInt32Method(module);
        typeDef.Methods.Add(virtualProtect);
        typeDef.Methods.Add(keyByte);
        typeDef.Methods.Add(readUInt32);
        typeDef.Methods.Add(CreateDecryptBodies(
            module, typeDef, blobField, virtualProtect, keyByte, readUInt32, bridgeUnmaskMethod));
        module.Types.Add(typeDef);
        return typeDef;
    }

    private static MethodDef CreateVirtualProtect(ModuleDef module)
    {
        var uint32 = module.CorLibTypes.UInt32;
        return new MethodDefUser(
            "VirtualProtect",
            MethodSig.CreateStatic(
                module.CorLibTypes.Boolean,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.UIntPtr,
                uint32,
                new ByRefSig(uint32)),
            MethodImplAttributes.PreserveSig,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PinvokeImpl)
        {
            ImplMap = new ImplMapUser(
                new ModuleRefUser(module, "kernel32"),
                "VirtualProtect",
                PInvokeAttributes.SupportsLastError | PInvokeAttributes.CallConvWinapi | PInvokeAttributes.NoMangle)
        };
    }

    private static MethodDef CreateKeyByteMethod(ModuleDef module)
    {
        var method = new MethodDefUser(
            "KeyByte",
            MethodSig.CreateStatic(
                module.CorLibTypes.Byte,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32,
                module.CorLibTypes.UInt32,
                module.CorLibTypes.UInt32),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var sLocal = new Local(module.CorLibTypes.UInt32);
        body.Variables.Add(sLocal);

        // uint s = nLo ^ unchecked((uint)(j * 0x9E3779B9u)) ^ unchecked(nHi * 0x85EBCA6Bu);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x9E3779B9u)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x85EBCA6Bu)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // s ^= s >> 16;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // s = unchecked(s * 0x7FEB352Du);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x7FEB352Du)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // s ^= s >> 15;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(15));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // return (byte)(key[(j + (int)(nLo & 31u)) & 31] ^ (s & 0xFFu) ^ ((s >> 8) & 0xFFu));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.CreateLdcI4(31));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.CreateLdcI4(31));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0xFF));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.CreateLdcI4(0xFF));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateReadUInt32Method(ModuleDef module)
    {
        var method = new MethodDefUser(
            "ReadUInt32",
            MethodSig.CreateStatic(
                module.CorLibTypes.UInt32,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(24));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateDecryptBodies(
        ModuleDef module,
        TypeDef declaringType,
        FieldDef blobField,
        MethodDef virtualProtect,
        MethodDef keyByteMethod,
        MethodDef readUInt32Method,
        MethodDef? bridgeUnmaskMethod)
    {
        var method = new MethodDefUser(
            "DecryptBodies",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var marshalType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "Marshal");
        var moduleType = FrameworkReferences.Type(module, "System.Reflection", "Module");
        var typeType = FrameworkReferences.Type(module, "System", "Type");
        var runtimeTypeHandle = FrameworkReferences.Type(module, "System", "RuntimeTypeHandle");
        var intPtrType = FrameworkReferences.Type(module, "System", "IntPtr");
        var arrayType = FrameworkReferences.Type(module, "System", "Array");

        var getTypeFromHandle = new MemberRefUser(module, "GetTypeFromHandle",
            MethodSig.CreateStatic(new ClassSig(typeType), new ValueTypeSig(runtimeTypeHandle)), typeType);
        var getModule = new MemberRefUser(module, "get_Module",
            MethodSig.CreateInstance(new ClassSig(moduleType)), typeType);
        var getHinstance = new MemberRefUser(module, "GetHINSTANCE",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr, new ClassSig(moduleType)), marshalType);
        var intPtrAdd = new MemberRefUser(module, "Add",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), intPtrType);
        var readInt32 = new MemberRefUser(module, "ReadInt32",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), marshalType);
        var readByte = new MemberRefUser(module, "ReadByte",
            MethodSig.CreateStatic(module.CorLibTypes.Byte, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), marshalType);
        var writeByte = new MemberRefUser(module, "WriteByte",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32, module.CorLibTypes.Byte), marshalType);
        var arrayClear = new MemberRefUser(module, "Clear",
            MethodSig.CreateStatic(module.CorLibTypes.Void, new ClassSig(arrayType), module.CorLibTypes.Int32, module.CorLibTypes.Int32), arrayType);
        var env = FrameworkReferences.Type(module, "System", "Environment");
        var failFast = new MemberRefUser(module, "FailFast",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.String), env);
        var dllNotFound = FrameworkReferences.Type(module, "System", "DllNotFoundException");
        var entryNotFound = FrameworkReferences.Type(module, "System", "EntryPointNotFoundException");
        var platformNotSupported = FrameworkReferences.Type(module, "System", "PlatformNotSupportedException");
        var pnsCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), platformNotSupported);

        var addr = new Local(module.CorLibTypes.IntPtr);
        var blob = new Local(module.CorLibTypes.IntPtr);
        var count = new Local(module.CorLibTypes.Int32);
        var formatVersion = new Local(module.CorLibTypes.Int32);
        var keyBuf = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var k = new Local(module.CorLibTypes.Int32);
        var tableLen = new Local(module.CorLibTypes.Int32);
        var table = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var i = new Local(module.CorLibTypes.Int32);
        var entryOff = new Local(module.CorLibTypes.Int32);
        var rva = new Local(module.CorLibTypes.Int32);
        var header = new Local(module.CorLibTypes.Int32);
        var size = new Local(module.CorLibTypes.Int32);
        var nonceLo = new Local(module.CorLibTypes.UInt32);
        var nonceHi = new Local(module.CorLibTypes.UInt32);
        var j = new Local(module.CorLibTypes.Int32);
        var byteOff = new Local(module.CorLibTypes.Int32);
        var plainByte = new Local(module.CorLibTypes.Int32);
        var oldProtect = new Local(module.CorLibTypes.UInt32);
        var restoredProtect = new Local(module.CorLibTypes.UInt32);
        var scrubPtr = new Local(module.CorLibTypes.IntPtr);
        var scrubLen = new Local(module.CorLibTypes.Int32);

        foreach (var local in new[]
                 {
                     addr, blob, count, formatVersion, keyBuf, k, tableLen, table,
                     i, entryOff, rva, header, size, nonceLo, nonceHi, j,
                     byteOff, plainByte, oldProtect, restoredProtect, scrubPtr, scrubLen
                 })
        {
            body.Variables.Add(local);
        }

        var tryStart = Instruction.Create(OpCodes.Ldtoken, declaringType);
        var ret = Instruction.Create(OpCodes.Ret);
        var leaveEnd = Instruction.Create(OpCodes.Leave, ret);

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getTypeFromHandle));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getModule));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getHinstance));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveEnd));
        // Marshal.GetHINSTANCE returns -1 for a dynamic module. That is not a mapped image.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveEnd));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsflda, blobField));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, blob));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.CountOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, count));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, count));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, leaveEnd));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.FormatVersionOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, formatVersion));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, formatVersion));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.FormatVersion));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, leaveEnd));

        // Unmask masterKey from _blob[24..55] using keyMask[k] = Magic[k & 15] ^ ((k * 37 + 0xA5) & 0xFF).
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        var keyCheck = Instruction.Create(OpCodes.Ldloc, k);
        var keyBody = Instruction.Create(OpCodes.Ldloc, keyBuf);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, keyCheck));

        body.Instructions.Add(keyBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeyOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.CreateLdcI4(15));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.CreateLdcI4(37));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.CreateLdcI4(0xA5));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.CreateLdcI4(0xFF));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        body.Instructions.Add(keyCheck);
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, keyBody));

        if (bridgeUnmaskMethod is not null)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, bridgeUnmaskMethod));
        }

        // Decrypt the count * 20 entry table into local byte[] table.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, count));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2EntrySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, table));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        var tblCheck = Instruction.Create(OpCodes.Ldloc, k);
        var tblBody = Instruction.Create(OpCodes.Ldloc, table);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, tblCheck));

        body.Instructions.Add(tblBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2HeaderSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)MethodEncryptionMetadata.TableNonceLo)));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)MethodEncryptionMetadata.TableNonceHi)));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, keyByteMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        body.Instructions.Add(tblCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, tblBody));

        // Decrypt each method body using its per-method nonce.
        var loopCheck = Instruction.Create(OpCodes.Ldloc, i);
        var innerCheck = Instruction.Create(OpCodes.Ldloc, j);
        var next = Instruction.Create(OpCodes.Ldloc, i);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, i));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        var loopBody = Instruction.Create(OpCodes.Ldloc, i);
        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2EntrySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, entryOff));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, rva));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, header));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, size));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.CreateLdcI4(12));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nonceLo));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nonceHi));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rva));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.CreateLdcI4(60));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.CreateLdcI4(0x10000000));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceLo));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceHi));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, next));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rva));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, intPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.CreateLdcI4(0x40));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        var xorStart = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, xorStart));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Obfy method decryption: VirtualProtect failed."));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, failFast));

        body.Instructions.Add(xorStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, innerCheck));

        var innerBody = Instruction.Create(OpCodes.Ldloc, rva);
        body.Instructions.Add(innerBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, byteOff));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, byteOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceLo));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceHi));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, keyByteMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, plainByte));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, byteOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, plainByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeByte));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, j));

        body.Instructions.Add(innerCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, innerBody));

        // Restore original page protection so .text pages do not remain RWX.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rva));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, intPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, restoredProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Obfy method decryption: VirtualProtect restore failed."));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, failFast));

        body.Instructions.Add(next);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, i));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, count));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        // Scrub _blob[16 .. 56 + count * 20), temporary decrypted table, and masterKey in memory.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MagicLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, intPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubPtr));

        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2HeaderSize - MethodEncryptionMetadata.MagicLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubLen));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubPtr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.CreateLdcI4(0x40));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        var scrubLoopStart = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, scrubLoopStart));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Obfy method decryption: VirtualProtect failed."));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, failFast));

        body.Instructions.Add(scrubLoopStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        var scrubCheck = Instruction.Create(OpCodes.Ldloc, k);
        var scrubBody = Instruction.Create(OpCodes.Ldloc, scrubPtr);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, scrubCheck));

        body.Instructions.Add(scrubBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        body.Instructions.Add(scrubCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, scrubBody));

        var clearLocals = Instruction.Create(OpCodes.Ldloc, table);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubPtr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, restoredProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, clearLocals));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Obfy method decryption: VirtualProtect restore failed."));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, failFast));

        body.Instructions.Add(clearLocals);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, arrayClear));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, arrayClear));

        body.Instructions.Add(leaveEnd);
        var catchDll = EmitPlatformNotSupportedCatch(body.Instructions, table, keyBuf, arrayClear, pnsCtor);
        var catchEntry = EmitPlatformNotSupportedCatch(body.Instructions, table, keyBuf, arrayClear, pnsCtor);
        body.Instructions.Add(ret);

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchDll,
            HandlerStart = catchDll,
            HandlerEnd = catchEntry,
            CatchType = dllNotFound
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchDll,
            HandlerStart = catchEntry,
            HandlerEnd = ret,
            CatchType = entryNotFound
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    private static Instruction EmitPlatformNotSupportedCatch(
        IList<Instruction> instructions,
        Local tableLocal,
        Local keyBufLocal,
        IMethod arrayClear,
        IMethod pnsCtor)
    {
        var catchStart = Instruction.Create(OpCodes.Pop);
        var clearKeyStart = Instruction.Create(OpCodes.Ldloc, keyBufLocal);
        var throwStart = Instruction.Create(OpCodes.Ldstr, "Method encryption requires Windows (kernel32!VirtualProtect).");

        instructions.Add(catchStart);
        instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLocal));
        instructions.Add(Instruction.Create(OpCodes.Brfalse, clearKeyStart));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldlen));
        instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        instructions.Add(Instruction.Create(OpCodes.Call, arrayClear));

        instructions.Add(clearKeyStart);
        instructions.Add(Instruction.Create(OpCodes.Brfalse, throwStart));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBufLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBufLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldlen));
        instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        instructions.Add(Instruction.Create(OpCodes.Call, arrayClear));

        instructions.Add(throwStart);
        instructions.Add(Instruction.Create(OpCodes.Newobj, pnsCtor));
        instructions.Add(Instruction.Create(OpCodes.Throw));
        return catchStart;
    }
}
