using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Injects anti-tampering protection into assemblies.
/// Stores a SHA-256 of the PE image (hash slot zeroed) and verifies it at runtime.
/// </summary>
public class AntiTamperObfuscator : IObfuscator
{
    private readonly ILogger<AntiTamperObfuscator> _logger;

    public AntiTamperObfuscator(ILogger<AntiTamperObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "AntiTamper";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.AntiTamper;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) =>
        settings.Protection.AntiTamper.Enabled && RuntimeProfileGating.AllowsAntiTamper(settings.RuntimeProfile);

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.Protection.AntiTamper;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting anti-tamper protection injection");

        try
        {
            var wantsMethodEncryptionBridge =
                context.Settings.Protection.MethodEncryption &&
                RuntimeProfileGating.AllowsPeMutation(context.Settings.RuntimeProfile) &&
                !context.Settings.Packing.Enabled;
            var wantsVirtualizationBridge = VirtualizationObfuscator.IsActive(context.Settings);
            var bridgeSecret = (context.IntegrityBoundKeyFields.Count > 0 || wantsMethodEncryptionBridge || wantsVirtualizationBridge)
                ? context.IntegrityBridgeSecret
                : null;
            var hasBridge = bridgeSecret is { Length: 32 };

            var antiTamperType = InjectAntiTamperType(module, bridgeSecret, out var unmaskMethod);
            RuntimeInjection.Register(context, antiTamperType);

            context.AntiTamperMetadata = AntiTamperMetadata.Injected;

            // Add check to entry point if configured
            if (settings.CheckEntryPoint && module.EntryPoint != null &&
                InjectVerificationCall(module.EntryPoint, antiTamperType))
            {
                stats.ProtectionsApplied++;
                _logger.LogDebug("Injected anti-tamper check at entry point");
            }

            // Add check to module initializer if configured
            if (settings.CheckModuleInitializer)
            {
                var verifyMethod = antiTamperType.FindMethod("Verify")
                    ?? throw new InvalidOperationException("Anti-tamper verify method was not injected.");
                RuntimeInjection.AppendHelperModuleInitializerCall(context, module, verifyMethod);
                stats.ProtectionsApplied++;
                _logger.LogDebug("Injected anti-tamper check at module initializer");
            }

            if (stats.ProtectionsApplied == 0)
            {
                const string noneInjected =
                    "Anti-tamper is enabled but no verification call was injected (no entry point and no module initializer).";
                _logger.LogError("{Message}", noneInjected);
                return Task.FromResult(ObfuscationResult.Failed(noneInjected));
            }

            if (hasBridge && unmaskMethod is not null)
            {
                foreach (var (cctor, keyField) in context.IntegrityBoundKeyFields)
                    InjectUnmaskCall(cctor, keyField, unmaskMethod);
            }

            _logger.LogInformation("Applied {Count} anti-tamper protections", stats.ProtectionsApplied);

            // Emitted unconditionally: at obfuscation time we cannot know whether the consumer will
            // publish as single-file. The runtime still skips when Assembly.Location is empty
            // (single-file) or for packed ALC/LoadFromStream loads (hashing the launcher would false-fail).
            const string singleFileWarning =
                "Anti-tamper: the integrity check verifies the assembly file on disk and is skipped for " +
                "single-file / self-contained deployments (Assembly.Location is empty) and packed ALC/" +
                "LoadFromStream loads. Ship a file-based, unpacked deployment for tamper protection to take effect.";
            context.Warnings.Add(singleFileWarning);
            _logger.LogWarning("{Warning}", singleFileWarning);

            if (context.Settings.Packing.Enabled)
            {
                const string packingWarning =
                    "Anti-tamper is skipped at runtime for packed ALC/LoadFromStream loads. " +
                    "The launcher will not verify the embedded payload.";
                context.Warnings.Add(packingWarning);
                _logger.LogWarning("{Warning}", packingWarning);
            }

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Anti-tamper injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Anti-tamper injection failed: {ex.Message}", ex));
        }
    }

    private static TypeDef InjectAntiTamperType(
        ModuleDef module,
        byte[]? bridgeSecret,
        out MethodDef? unmaskMethod)
    {
        var hasBridge = bridgeSecret is { Length: 32 };
        var blobSize = hasBridge ? AssemblyHashComputer.BridgeBlobSize : AssemblyHashComputer.BlobSize;
        var magic = hasBridge ? AssemblyHashComputer.BridgeMagic : AssemblyHashComputer.Magic;

        // Create internal static class for anti-tamper
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<AntiTamper>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

        var blobType = new TypeDefUser("Obfy.Runtime", "<AntiTamperBlob>",
            FrameworkReferences.Type(module, "System", "ValueType"));
        blobType.Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit;
        blobType.ClassLayout = new ClassLayoutUser(1, (uint)blobSize);
        typeDef.NestedTypes.Add(blobType);

        var blob = new byte[blobSize];
        Buffer.BlockCopy(magic, 0, blob, 0, magic.Length);
        if (hasBridge)
            Buffer.BlockCopy(bridgeSecret!, 0, blob, AssemblyHashComputer.BridgeSecretOffset, AssemblyHashComputer.BridgeSecretSize);

        var blobField = new FieldDefUser(
            "_blob",
            new FieldSig(blobType.ToTypeSig()),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = blob
        };
        typeDef.Fields.Add(blobField);

        var verifiedField = new FieldDefUser(
            "_v",
            new FieldSig(module.CorLibTypes.Boolean),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(verifiedField);

        FieldDef? bridgeField = null;
        unmaskMethod = null;
        if (hasBridge)
        {
            bridgeField = new FieldDefUser(
                "_bridge",
                new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
                FieldAttributes.Private | FieldAttributes.Static);
            typeDef.Fields.Add(bridgeField);
        }

        var findOffset = CreateFindHashOffsetMethod(module, hasBridge);
        typeDef.Methods.Add(findOffset);

        var readUInt16 = CreateReadUInt16Method(module);
        typeDef.Methods.Add(readUInt16);

        var readUInt32 = CreateReadUInt32Method(module);
        typeDef.Methods.Add(readUInt32);

        var tryRvaToOffset = CreateTryRvaToOffsetMethod(module, readUInt32);
        typeDef.Methods.Add(tryRvaToOffset);

        var resolveStrongNameRange = CreateResolveStrongNameRangeMethod(module, readUInt16, readUInt32, tryRvaToOffset);
        typeDef.Methods.Add(resolveStrongNameRange);

        var verifyMethod = CreateVerifyMethod(
            module, verifiedField, blobField, bridgeField, findOffset, resolveStrongNameRange, hasBridge);
        typeDef.Methods.Add(verifyMethod);

        if (hasBridge && bridgeField is not null)
        {
            unmaskMethod = CreateUnmaskKeyMethod(module, bridgeField, verifyMethod);
            typeDef.Methods.Add(unmaskMethod);
        }

        module.Types.Add(typeDef);

        return typeDef;
    }

    private static MethodDef CreateUnmaskKeyMethod(ModuleDef module, FieldDef bridgeField, MethodDef verifyMethod)
    {
        var method = new MethodDefUser(
            "UnmaskKey",
            MethodSig.CreateStatic(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Byte)),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var bridgeLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var iLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(bridgeLocal);
        body.Variables.Add(iLocal);

        var retLabel = Instruction.Create(OpCodes.Ret);
        var haveBridge = Instruction.Create(OpCodes.Ldloc, bridgeLocal);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var loopBody = Instruction.Create(OpCodes.Ldarg_0);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, retLabel));

        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, bridgeField));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, haveBridge));

        // If a .cctor ran before Main() (CheckEntryPoint = true, CheckModuleInitializer = false),
        // run Verify() now; if Verify() was patched to `ret`, _bridge remains null and key stays masked.
        body.Instructions.Add(Instruction.Create(OpCodes.Call, verifyMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, bridgeField));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, retLabel));

        body.Instructions.Add(haveBridge);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, retLabel));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Rem_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        body.Instructions.Add(retLabel);
        body.UpdateInstructionOffsets();
        return method;
    }

    private static void InjectUnmaskCall(MethodDef cctor, FieldDef keyField, MethodDef unmaskMethod)
    {
        if (cctor.Body is not { } body || body.Instructions.Count == 0)
            throw new InvalidOperationException("Decryptor static constructor has no IL body.");

        var lastIndex = body.Instructions.Count - 1;
        if (body.Instructions[lastIndex].OpCode != OpCodes.Ret)
            throw new InvalidOperationException("Decryptor static constructor does not end with ret.");

        body.Instructions.Insert(lastIndex, Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Insert(lastIndex + 1, Instruction.Create(OpCodes.Call, unmaskMethod));
        if (body.MaxStack < 8)
            body.MaxStack = 8;
        body.UpdateInstructionOffsets();
    }

    private static MethodDef CreateReadUInt16Method(ModuleDef module)
    {
        var method = new MethodDefUser(
            "ReadUInt16",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.Int32),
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
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateReadUInt32Method(ModuleDef module)
    {
        var method = new MethodDefUser(
            "ReadUInt32",
            MethodSig.CreateStatic(module.CorLibTypes.Int64, new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.Int32),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));

        for (var byteIdx = 1; byteIdx < 4; byteIdx++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.CreateLdcI4(byteIdx));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
            body.Instructions.Add(Instruction.CreateLdcI4(byteIdx * 8));
            body.Instructions.Add(Instruction.Create(OpCodes.Shl));
            body.Instructions.Add(Instruction.Create(OpCodes.Or));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateTryRvaToOffsetMethod(ModuleDef module, MethodDef readUInt32)
    {
        var method = new MethodDefUser(
            "TryRvaToOffset",
            MethodSig.CreateStatic(
                module.CorLibTypes.Int32,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int64,
                module.CorLibTypes.Int64),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var iLocal = new Local(module.CorLibTypes.Int32);
        var recLongLocal = new Local(module.CorLibTypes.Int64);
        var recLocal = new Local(module.CorLibTypes.Int32);
        var vaLocal = new Local(module.CorLibTypes.Int64);
        var rawSizeLocal = new Local(module.CorLibTypes.Int64);
        var rawPtrLocal = new Local(module.CorLibTypes.Int64);
        var withinLocal = new Local(module.CorLibTypes.Int64);
        var fileOffLocal = new Local(module.CorLibTypes.Int64);
        foreach (var local in new[] { iLocal, recLongLocal, recLocal, vaLocal, rawSizeLocal, rawPtrLocal, withinLocal, fileOffLocal })
            body.Variables.Add(local);

        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var loopBody = Instruction.Create(OpCodes.Ldarg_1);
        var nextIter = Instruction.Create(OpCodes.Ldloc, iLocal);
        var failRet = Instruction.Create(OpCodes.Ldc_I4_M1);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        // recLong = (long)sectionStart + (long)i * 40L
        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, recLongLocal));

        // if (recLong < 0L || recLong > (long)pe.Length - 40L) return -1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, recLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, failRet));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, recLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, failRet));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, recLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, recLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, recLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(12));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vaLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, recLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, rawSizeLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, recLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(20));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, rawPtrLocal));

        // if (rva < va) continue;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, nextIter));

        // within = rva - va; if (within >= rawSize) continue;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, withinLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, withinLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rawSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, nextIter));

        // if (within + dataSize > rawSize) return -1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, withinLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_S, method.Parameters[4]));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rawSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, failRet));

        // fileOff = rawPtr + within; if (fileOff + dataSize > (long)pe.Length) return -1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rawPtrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, withinLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, fileOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, fileOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_S, method.Parameters[4]));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, failRet));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, fileOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(nextIter);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        body.Instructions.Add(failRet);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateResolveStrongNameRangeMethod(
        ModuleDef module,
        MethodDef readUInt16,
        MethodDef readUInt32,
        MethodDef tryRvaToOffset)
    {
        var method = new MethodDefUser(
            "ResolveStrongNameRange",
            MethodSig.CreateStatic(
                module.CorLibTypes.Int32,
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Int32)),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var lfanewLocal = new Local(module.CorLibTypes.Int64);
        var peOffLocal = new Local(module.CorLibTypes.Int32);
        var numSectionsLocal = new Local(module.CorLibTypes.Int32);
        var sizeOfOptionalLocal = new Local(module.CorLibTypes.Int32);
        var optLocal = new Local(module.CorLibTypes.Int32);
        var sectionStartLocal = new Local(module.CorLibTypes.Int64);
        var peMagicLocal = new Local(module.CorLibTypes.Int32);
        var ddOffsetLocal = new Local(module.CorLibTypes.Int32);
        var comRvaLocal = new Local(module.CorLibTypes.Int64);
        var comSizeLocal = new Local(module.CorLibTypes.Int64);
        var comOffLocal = new Local(module.CorLibTypes.Int32);
        var snRvaLocal = new Local(module.CorLibTypes.Int64);
        var snSizeLocal = new Local(module.CorLibTypes.Int64);
        var snOffLocal = new Local(module.CorLibTypes.Int32);
        var certOffsetLocal = new Local(module.CorLibTypes.Int64);
        var certSizeLocal = new Local(module.CorLibTypes.Int64);
        var minCertOffLocal = new Local(module.CorLibTypes.Int64);
        var secIdxLocal = new Local(module.CorLibTypes.Int32);
        var secRecLongLocal = new Local(module.CorLibTypes.Int64);
        var secRawSizeLocal = new Local(module.CorLibTypes.Int64);
        var secRawPtrLocal = new Local(module.CorLibTypes.Int64);
        var secEndLocal = new Local(module.CorLibTypes.Int64);
        foreach (var local in new[]
                 {
                     lfanewLocal, peOffLocal, numSectionsLocal, sizeOfOptionalLocal,
                     optLocal, sectionStartLocal, peMagicLocal, ddOffsetLocal,
                     comRvaLocal, comSizeLocal, comOffLocal, snRvaLocal, snSizeLocal, snOffLocal,
                     certOffsetLocal, certSizeLocal, minCertOffLocal, secIdxLocal,
                     secRecLongLocal, secRawSizeLocal, secRawPtrLocal, secEndLocal
                 })
        {
            body.Variables.Add(local);
        }

        var retNoClr = Instruction.Create(OpCodes.Ldc_I4_1);
        var retFail = Instruction.Create(OpCodes.Ldc_I4_M1);
        var retOkZero = Instruction.Create(OpCodes.Ldc_I4_0);
        var isPe32Plus = Instruction.Create(OpCodes.Ldloc, optLocal);
        var haveDdOffset = Instruction.Create(OpCodes.Ldloc, ddOffsetLocal);
        var checkSnSign = Instruction.Create(OpCodes.Ldloc, snRvaLocal);

        // snOut[0] = 0 (snOff); snOut[1] = 0 (snSize); snOut[2] = -1 (checkSumOff);
        // snOut[3] = -1 (certDirOff); snOut[4] = pe.Length (hashLength)
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        // if (pe.Length < 0x40 || pe[0] != 'M' || pe[1] != 'Z') return 1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(0x40));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retNoClr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(0x4D));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retNoClr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(0x5A));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retNoClr));

        // lfanew = ReadUInt32(pe, 0x3C);
        // if (lfanew < 0x40 || lfanew > (long)pe.Length - 26L) return -1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.CreateLdcI4(0x3C));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, lfanewLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lfanewLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0x40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retFail));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lfanewLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(26));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, retFail));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lfanewLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, peOffLocal));

        // Validate "PE\0\0"
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(0x50));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retFail));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(0x45));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retFail));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, retFail));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, retFail));

        // numSections = ReadUInt16(pe, peOff + 6);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peOffLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(6));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt16));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, numSectionsLocal));

        // sizeOfOptional = ReadUInt16(pe, peOff + 20);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peOffLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(20));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt16));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sizeOfOptionalLocal));

        // opt = peOff + 24; sectionStart = (long)opt + (long)sizeOfOptional;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peOffLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(24));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, optLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, optLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sizeOfOptionalLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sectionStartLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sectionStartLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, retFail));

        // peMagic = ReadUInt16(pe, opt);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, optLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt16));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, peMagicLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peMagicLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0x20B));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, isPe32Plus));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peMagicLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0x10B));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retFail));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, optLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(96));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, haveDdOffset));

        body.Instructions.Add(isPe32Plus);
        body.Instructions.Add(Instruction.CreateLdcI4(112));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, ddOffsetLocal));

        // if ((ddOffset - opt) + 15 * 8 > sizeOfOptional) return 1;
        body.Instructions.Add(haveDdOffset);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, optLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.CreateLdcI4(15 * 8));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sizeOfOptionalLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, retNoClr));

        // if ((long)ddOffset > (long)pe.Length - 15 * 8L) return -1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(15 * 8));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, retFail));

        // if (ReadUInt32(pe, ddOffset - 4) <= 14L) return 1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.CreateLdcI4(14));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, retNoClr));

        // Record CheckSum (opt + 64) and Authenticode DataDirectory[4] (ddOffset + 32)
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, optLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(64));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(32));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        // Check trailing Authenticode signature: certOffset > 0 && certSize > 0 && certOffset + certSize == pe.Length
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(32));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, certOffsetLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(36));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, certSizeLocal));

        var afterCertCheck = Instruction.Create(OpCodes.Ldarg_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, certOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, afterCertCheck));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, certSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, afterCertCheck));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, certOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, certSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, afterCertCheck));

        // Compute minCertOff = max(sectionStart + numSections * 40, max(rawPtr + rawSize))
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sectionStartLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, numSectionsLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, minCertOffLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, secIdxLocal));
        var secLoopCheck = Instruction.Create(OpCodes.Ldloc, secIdxLocal);
        var secLoopBody = Instruction.Create(OpCodes.Ldloc, sectionStartLocal);
        var secLoopNext = Instruction.Create(OpCodes.Ldloc, secIdxLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, secLoopCheck));

        body.Instructions.Add(secLoopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secIdxLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, secRecLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secRecLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retFail));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secRecLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, retFail));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secRecLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, secRawSizeLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secRawSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, secLoopNext));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secRecLongLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(20));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, secRawPtrLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secRawPtrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secRawSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, secEndLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secEndLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, minCertOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, secLoopNext));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, secEndLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, minCertOffLocal));

        body.Instructions.Add(secLoopNext);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, secIdxLocal));
        body.Instructions.Add(secLoopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, numSectionsLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, secLoopBody));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, certOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, minCertOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, afterCertCheck));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, certOffsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(int.MaxValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, afterCertCheck));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, certOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        // comRva = ReadUInt32(pe, ddOffset + 14 * 8);
        // comSize = ReadUInt32(pe, ddOffset + 14 * 8 + 4);
        body.Instructions.Add(afterCertCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(14 * 8));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, comRvaLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ddOffsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(14 * 8 + 4));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, comSizeLocal));

        // if (comRva == 0L) return 1; if (comSize < 40L) return -1;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comRvaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, retNoClr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comSizeLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retFail));

        // comOff = TryRvaToOffset(pe, (int)sectionStart, numSections, comRva, 40L);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sectionStartLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, numSectionsLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comRvaLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, tryRvaToOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, comOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retFail));

        // snRva = ReadUInt32(pe, comOff + 32); snSize = ReadUInt32(pe, comOff + 36);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comOffLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(32));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, snRvaLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comOffLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(36));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, snSizeLocal));

        // if (snRva == 0L && snSize == 0L) return 0;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snRvaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, checkSnSign));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, retOkZero));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, retFail));

        // if (snRva == 0L || snSize <= 0L || snSize > int.MaxValue) return -1;
        body.Instructions.Add(checkSnSign);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, retFail));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, retFail));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(int.MaxValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, retFail));

        // snOff = TryRvaToOffset(pe, (int)sectionStart, numSections, snRva, snSize);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sectionStartLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, numSectionsLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snRvaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, tryRvaToOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retFail));

        // Reject StrongName range overlapping the CLR header [comOff, comOff + 40)
        var snRangeOk = Instruction.Create(OpCodes.Ldarg_1);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comOffLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(40));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, snRangeOk));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, comOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, retFail));

        // snOut[0] = snOff; snOut[1] = (int)snSize; return 0;
        body.Instructions.Add(snRangeOk);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        body.Instructions.Add(retOkZero);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(retNoClr);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(retFail);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateFindHashOffsetMethod(ModuleDef module, bool hasBridge)
    {
        var method = new MethodDefUser(
            "FindHashOffset",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, new SZArraySig(module.CorLibTypes.Byte)),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var magicLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var iLocal = new Local(module.CorLibTypes.Int32);
        var jLocal = new Local(module.CorLibTypes.Int32);
        var maxLocal = new Local(module.CorLibTypes.Int32);
        var foundOffsetLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(magicLocal);
        body.Variables.Add(iLocal);
        body.Variables.Add(jLocal);
        body.Variables.Add(maxLocal);
        body.Variables.Add(foundOffsetLocal);

        var magic = hasBridge ? AssemblyHashComputer.BridgeMagic : AssemblyHashComputer.Magic;
        var blobSize = hasBridge ? AssemblyHashComputer.BridgeBlobSize : AssemblyHashComputer.BlobSize;
        body.Instructions.Add(Instruction.CreateLdcI4(magic.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        for (var m = 0; m < magic.Length; m++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Dup));
            body.Instructions.Add(Instruction.CreateLdcI4(m));
            body.Instructions.Add(Instruction.CreateLdcI4(magic[m]));
            body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));
        }
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, magicLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(blobSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, maxLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, foundOffsetLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        var iCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var iBody = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, iCheck));

        body.Instructions.Add(iBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, jLocal));
        var jCheck = Instruction.Create(OpCodes.Ldloc, jLocal);
        var jBody = Instruction.Create(OpCodes.Ldarg_0);
        var nextI = Instruction.Create(OpCodes.Ldloc, iLocal);
        var ambiguousRet = Instruction.Create(OpCodes.Ldc_I4_M1);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, jCheck));

        body.Instructions.Add(jBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, jLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, magicLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, jLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, nextI));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, jLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, jLocal));

        body.Instructions.Add(jCheck);
        body.Instructions.Add(Instruction.CreateLdcI4(magic.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, jBody));

        // Reject ambiguous duplicate markers (returns -1 so Verify() fails closed).
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, foundOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, ambiguousRet));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(magic.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, foundOffsetLocal));

        body.Instructions.Add(nextI);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(iCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, maxLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, iBody));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, foundOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(ambiguousRet);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateVerifyMethod(
        ModuleDef module,
        FieldDef verifiedField,
        FieldDef blobField,
        FieldDef? bridgeField,
        MethodDef findOffset,
        MethodDef resolveStrongNameRange,
        bool hasBridge)
    {
        var method = new MethodDefUser(
            "Verify",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var slotSize = hasBridge
            ? AssemblyHashComputer.HashSize + AssemblyHashComputer.BridgeSecretSize
            : AssemblyHashComputer.HashSize;

        var assemblyType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var environmentType = FrameworkReferences.Type(module, "System", "Environment");
        var fileType = FrameworkReferences.Type(module, "System.IO", "File");
        var sha256Type = FrameworkReferences.Type(module, "System.Security.Cryptography", "SHA256");
        var bufferType = FrameworkReferences.Type(module, "System", "Buffer");
        var disposableType = FrameworkReferences.Type(module, "System", "IDisposable");

        var pathLocal = new Local(module.CorLibTypes.String);
        var bytesLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var storedLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var computedLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var offsetLocal = new Local(module.CorLibTypes.Int32);
        var iLocal = new Local(module.CorLibTypes.Int32);
        var snOffLocal = new Local(module.CorLibTypes.Int32);
        var snSizeLocal = new Local(module.CorLibTypes.Int32);
        var checkSumOffLocal = new Local(module.CorLibTypes.Int32);
        var certDirOffLocal = new Local(module.CorLibTypes.Int32);
        var hashLenLocal = new Local(module.CorLibTypes.Int32);
        var fromProcessPathLocal = new Local(module.CorLibTypes.Boolean);
        var snOutLocal = new Local(new SZArraySig(module.CorLibTypes.Int32));
        var statusLocal = new Local(module.CorLibTypes.Int32);
        var shaLocal = new Local(new ClassSig(sha256Type));
        foreach (var local in new[]
                 {
                     pathLocal, bytesLocal, storedLocal, computedLocal, offsetLocal, iLocal,
                     snOffLocal, snSizeLocal, checkSumOffLocal, certDirOffLocal, hashLenLocal,
                     fromProcessPathLocal, snOutLocal, statusLocal, shaLocal
                 })
        {
            body.Variables.Add(local);
        }

        Local? maskedSecretLocal = null;
        Local? bridgeLocal = null;
        Local? rawBlobLocal = null;
        MemberRef? initArray = null;
        if (hasBridge)
        {
            maskedSecretLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
            bridgeLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
            rawBlobLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
            body.Variables.Add(maskedSecretLocal);
            body.Variables.Add(bridgeLocal);
            body.Variables.Add(rawBlobLocal);

            var runtimeHelpers = FrameworkReferences.Type(module, "System.Runtime.CompilerServices", "RuntimeHelpers");
            initArray = new MemberRefUser(
                module,
                "InitializeArray",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Void,
                    new ClassSig(FrameworkReferences.Type(module, "System", "Array")),
                    new ValueTypeSig(FrameworkReferences.Type(module, "System", "RuntimeFieldHandle"))),
                runtimeHelpers);
        }

        var getExecutingAssembly = new MemberRefUser(module, "GetExecutingAssembly",
            MethodSig.CreateStatic(new ClassSig(assemblyType)), assemblyType);
        var getEntryAssembly = new MemberRefUser(module, "GetEntryAssembly",
            MethodSig.CreateStatic(new ClassSig(assemblyType)), assemblyType);
        var getLocation = new MemberRefUser(module, "get_Location",
            MethodSig.CreateInstance(module.CorLibTypes.String), assemblyType);
        var getProcessPath = new MemberRefUser(module, "get_ProcessPath",
            MethodSig.CreateStatic(module.CorLibTypes.String), environmentType);
        var isNullOrEmpty = new MemberRefUser(module, "IsNullOrEmpty",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String),
            FrameworkReferences.Type(module, "System", "String"));
        var failFast = new MemberRefUser(module, "FailFast",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.String), environmentType);
        var readAllBytes = new MemberRefUser(module, "ReadAllBytes",
            MethodSig.CreateStatic(new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.String), fileType);
        var sha256Create = new MemberRefUser(module, "Create",
            MethodSig.CreateStatic(new ClassSig(sha256Type)), sha256Type);
        var computeHash = new MemberRefUser(module, "ComputeHash",
            MethodSig.CreateInstance(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            sha256Type);
        var dispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void), disposableType);
        var arrayType = FrameworkReferences.Type(module, "System", "Array");
        var blockCopy = new MemberRefUser(module, "BlockCopy",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                new ClassSig(arrayType),
                module.CorLibTypes.Int32,
                new ClassSig(arrayType),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            bufferType);

        var skipLabel = Instruction.Create(OpCodes.Ret);
        var setVerified = Instruction.Create(OpCodes.Ldc_I4_1);
        var markVerifiedFromMemory = hasBridge ? Instruction.Create(OpCodes.Volatile) : setVerified;
        var exitLabel = Instruction.Create(OpCodes.Ldstr, "Obfy anti-tamper: assembly integrity check failed");

        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, verifiedField));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, skipLabel));

        var tryStart = Instruction.Create(OpCodes.Call, getExecutingAssembly);
        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getLocation));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, pathLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, fromProcessPathLocal));
        var havePath = Instruction.Create(OpCodes.Ldloc, pathLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, pathLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isNullOrEmpty));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, havePath));

        // Environment.ProcessPath exists from .NET 6 on; the single-file fallback needs it.
        if (FrameworkReferences.SupportsProcessPath(module))
        {
            // Location empty: only fall back to ProcessPath when this assembly is the process
            // entry. ALC / LoadFromStream loads are a different assembly than the host and must skip.
            var skipPop = Instruction.Create(OpCodes.Pop);
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getEntryAssembly));
            body.Instructions.Add(Instruction.Create(OpCodes.Dup));
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, skipPop));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getExecutingAssembly));
            var processPath = Instruction.Create(OpCodes.Call, getProcessPath);
            body.Instructions.Add(Instruction.Create(OpCodes.Beq, processPath));
            body.Instructions.Add(Instruction.Create(OpCodes.Br, markVerifiedFromMemory));

            body.Instructions.Add(processPath);
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, pathLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, fromProcessPathLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, pathLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, isNullOrEmpty));
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, havePath));
            body.Instructions.Add(Instruction.Create(OpCodes.Br, markVerifiedFromMemory));
            body.Instructions.Add(skipPop);
            body.Instructions.Add(Instruction.Create(OpCodes.Br, markVerifiedFromMemory));
        }
        else
        {
            // No ProcessPath on this target (.NET Framework, netstandard, before .NET 6): an empty Location
            // is a single-file or in-memory load, which is documented as skipped.
            body.Instructions.Add(Instruction.Create(OpCodes.Br, markVerifiedFromMemory));
        }

        body.Instructions.Add(havePath);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readAllBytes));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bytesLocal));

        // Parse PE headers, CLR StrongNameSignature, CheckSum, DataDirectory[4], and hash length from PE image.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_5));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Int32.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, snOutLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOutLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, resolveStrongNameRange));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, statusLocal));

        var findBlobLabel = Instruction.Create(OpCodes.Ldloc, bytesLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, statusLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, exitLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, statusLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, findBlobLabel));
        // status == 1 (comRva == 0 or non-PE host): skip only on ProcessPath fallback (single-file bundle host),
        // otherwise fail closed because a loaded managed PE must have a valid CLR header.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, fromProcessPathLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, markVerifiedFromMemory));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, exitLabel));

        body.Instructions.Add(findBlobLabel);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, findOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));

        var checkSnRange = Instruction.Create(OpCodes.Ldloc, snOutLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, checkSnRange));
        // Missing hash blob: skip if we fell back to ProcessPath (e.g. compressed single-file bundle),
        // otherwise FailFast because the on-disk assembly was tampered with.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, fromProcessPathLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, markVerifiedFromMemory));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, exitLabel));

        body.Instructions.Add(checkSnRange);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOutLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOutLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, checkSumOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOutLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, certDirOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOutLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, hashLenLocal));

        // Reject Authenticode boundary if it precedes the anti-tamper hash (and bridge) slot or exceeds file length.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, hashLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(slotSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, exitLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, hashLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, exitLabel));

        var copyStoredHash = Instruction.CreateLdcI4(AssemblyHashComputer.HashSize);
        var doZeroSn = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, copyStoredHash));

        // Reject StrongName range overlapping the anti-tamper magic+hash(+bridge) blob [offset - 16, offset + slotSize).
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(slotSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, doZeroSn));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.Magic.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, exitLabel));

        body.Instructions.Add(doZeroSn);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        var snCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var snBody = Instruction.Create(OpCodes.Ldloc, bytesLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, snCheck));
        body.Instructions.Add(snBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snOffLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        body.Instructions.Add(snCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, snSizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, snBody));

        body.Instructions.Add(copyStoredHash);
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, storedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, storedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.HashSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, blockCopy));

        if (hasBridge)
        {
            body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.BridgeSecretSize));
            body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, maskedSecretLocal!));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytesLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
            body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.HashSize));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, maskedSecretLocal!));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.BridgeSecretSize));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, blockCopy));
        }

        // Zero hash (+ bridge) slot, PE OptionalHeader CheckSum (4 bytes), and DataDirectory[4] (8 bytes).
        EmitZeroFixedRange(body, bytesLocal, iLocal, offsetLocal, slotSize);
        EmitZeroFixedRange(body, bytesLocal, iLocal, checkSumOffLocal, 4);
        EmitZeroFixedRange(body, bytesLocal, iLocal, certDirOffLocal, 8);

        body.Instructions.Add(Instruction.Create(OpCodes.Call, sha256Create));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, shaLocal));
        var shaTryStart = Instruction.Create(OpCodes.Ldloc, shaLocal);
        var shaFinallyStart = Instruction.Create(OpCodes.Ldloc, shaLocal);
        var shaEndFinally = Instruction.Create(OpCodes.Endfinally);
        var shaAfterFinally = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(shaTryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bytesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, hashLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, computeHash));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, computedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, shaAfterFinally));

        body.Instructions.Add(shaFinallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, shaEndFinally));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, shaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));
        body.Instructions.Add(shaEndFinally);

        body.Instructions.Add(shaAfterFinally);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        var cmpCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var cmpBody = Instruction.Create(OpCodes.Ldloc, computedLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, cmpCheck));
        body.Instructions.Add(cmpBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, storedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, exitLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        body.Instructions.Add(cmpCheck);
        body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.HashSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, cmpBody));

        if (hasBridge)
        {
            // Disk path: reconstruct _bridge using the LIVE computed SHA-256 (computedLocal) so
            // patching the hash-check branch on a tampered binary still produces a broken key.
            EmitBridgeXorLoop(
                body, module, bridgeLocal!, iLocal, bridgeField!,
                maskedSecretLocal!, 0, computedLocal, 0);
            body.Instructions.Add(Instruction.Create(OpCodes.Br, setVerified));

            // In-memory / single-file fallback path: reconstruct _bridge from in-memory _blob.
            body.Instructions.Add(markVerifiedFromMemory);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, bridgeField!));
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, setVerified));
            body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.BridgeBlobSize));
            body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, rawBlobLocal!));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rawBlobLocal!));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, blobField));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, initArray!));
            EmitBridgeXorLoop(
                body, module, bridgeLocal!, iLocal, bridgeField!,
                rawBlobLocal!, AssemblyHashComputer.BridgeSecretOffset,
                rawBlobLocal!, AssemblyHashComputer.BridgeMagic.Length);
        }

        body.Instructions.Add(setVerified);
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, verifiedField));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, skipLabel));

        body.Instructions.Add(exitLabel);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, failFast));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, skipLabel));

        var catchStart = Instruction.Create(OpCodes.Pop);
        body.Instructions.Add(catchStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Obfy anti-tamper: assembly integrity check failed"));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, failFast));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, skipLabel));
        body.Instructions.Add(skipLabel);

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = shaTryStart,
            TryEnd = shaFinallyStart,
            HandlerStart = shaFinallyStart,
            HandlerEnd = shaAfterFinally
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchStart,
            HandlerStart = catchStart,
            HandlerEnd = skipLabel,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    private static void EmitBridgeXorLoop(
        CilBody body,
        ModuleDef module,
        Local bridgeLocal,
        Local iLocal,
        FieldDef bridgeField,
        Local leftLocal,
        int leftOffset,
        Local rightLocal,
        int rightOffset)
    {
        body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.BridgeSecretSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var loopBody = Instruction.Create(OpCodes.Ldloc, bridgeLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        EmitLoadOffsetByte(body, leftLocal, iLocal, leftOffset);
        EmitLoadOffsetByte(body, rightLocal, iLocal, rightOffset);
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.CreateLdcI4(AssemblyHashComputer.BridgeSecretSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bridgeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, bridgeField));
    }

    private static void EmitLoadOffsetByte(CilBody body, Local arrayLocal, Local indexLocal, int offset)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrayLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        if (offset != 0)
        {
            body.Instructions.Add(Instruction.CreateLdcI4(offset));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
    }

    private static void EmitZeroFixedRange(
        CilBody body,
        Local bytesLocal,
        Local iLocal,
        Local startOffsetLocal,
        int count)
    {
        var skipZero = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, startOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, skipZero));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        var zeroCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var zeroBody = Instruction.Create(OpCodes.Ldloc, bytesLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, zeroCheck));
        body.Instructions.Add(zeroBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, startOffsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        body.Instructions.Add(zeroCheck);
        body.Instructions.Add(Instruction.CreateLdcI4(count));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, zeroBody));
        body.Instructions.Add(skipZero);
    }

    private bool InjectVerificationCall(MethodDef method, TypeDef antiTamperType)
    {
        if (!method.HasBody)
            return false;

        var verifyMethod = antiTamperType.FindMethod("Verify");
        if (verifyMethod == null)
            return false;

        var body = method.Body;
        var instructions = body.Instructions;

        // Insert call to Verify at the beginning
        instructions.Insert(0, Instruction.Create(OpCodes.Call, verifyMethod));

        body.UpdateInstructionOffsets();
        return true;
    }
}
