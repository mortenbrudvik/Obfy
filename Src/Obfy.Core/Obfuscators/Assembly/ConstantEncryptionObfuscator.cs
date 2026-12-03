using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Encrypts numeric constants (int, long, float, double) in .NET assemblies.
/// </summary>
public class ConstantEncryptionObfuscator : IObfuscator
{
    private readonly ILogger<ConstantEncryptionObfuscator> _logger;

    public ConstantEncryptionObfuscator(ILogger<ConstantEncryptionObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "ConstantEncryption";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.ConstantEncryption;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.ConstantEncryption.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.ConstantEncryption;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting constant encryption with algorithm {Algorithm}", settings.Algorithm);

        try
        {
            // Generate encryption key for this assembly
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);

            // Store encrypted constants
            var encryptedConstants = new List<byte[]>();

            // Build decryptor type with methods for each constant type; defer adding to module
            // until at least one constant is encrypted so 0-item runs leave no dead decryptor.
            var decryptorType = CreateDecryptorType(module, key, settings.Algorithm, out var cctorPrefixCount);
            var decryptInt32 = decryptorType.FindMethod("DecryptInt32")
                ?? throw new InvalidOperationException("Constant decryptor DecryptInt32 missing.");
            var decryptInt64 = decryptorType.FindMethod("DecryptInt64")
                ?? throw new InvalidOperationException("Constant decryptor DecryptInt64 missing.");
            var decryptSingle = decryptorType.FindMethod("DecryptSingle")
                ?? throw new InvalidOperationException("Constant decryptor DecryptSingle missing.");
            var decryptDouble = decryptorType.FindMethod("DecryptDouble")
                ?? throw new InvalidOperationException("Constant decryptor DecryptDouble missing.");

            var skipVirtualized = VirtualizationObfuscator.IsActive(context.Settings)
                ? VirtualizationObfuscator.SelectSet(context)
                : null;
            var skippedForVm = skipVirtualized is { Count: > 0 } ? new HashSet<MethodDef>() : null;

            foreach (var type in module.GetTypes())
            {
                if (RuntimeInjection.IsInjectedHelper(context, type))
                    continue;
                if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.Constants, context.Warnings))
                    continue;

                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.Constants, context.Warnings))
                        continue;

                    if (skipVirtualized is not null && skipVirtualized.Contains(method))
                    {
                        skippedForVm?.Add(method);
                        continue;
                    }

                    stats.ConstantsEncrypted += EncryptMethodConstants(
                        method,
                        key,
                        settings,
                        encryptedConstants,
                        decryptInt32,
                        decryptInt64,
                        decryptSingle,
                        decryptDouble,
                        cancellationToken);
                }
            }

            if (encryptedConstants.Count > 0)
            {
                RuntimeInjection.AddType(context, decryptorType);
                StoreEncryptedConstants(module, decryptorType, encryptedConstants, cctorPrefixCount);
            }

            if (skippedForVm is { Count: > 0 })
            {
                context.ConstantEncryptionFallback = new PendingFallback(
                    module,
                    context,
                    decryptorType,
                    key,
                    settings,
                    encryptedConstants,
                    decryptInt32,
                    decryptInt64,
                    decryptSingle,
                    decryptDouble,
                    cctorPrefixCount,
                    skippedForVm);
            }

            _logger.LogInformation("Encrypted {Count} constants", stats.ConstantsEncrypted);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Constant encryption failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Constant encryption failed: {ex.Message}", ex));
        }
    }

    private static int EncryptMethodConstants(
        MethodDef method,
        byte[] key,
        ConstantEncryptionSettings settings,
        List<byte[]> encryptedConstants,
        MethodDef decryptInt32,
        MethodDef decryptInt64,
        MethodDef decryptSingle,
        MethodDef decryptDouble,
        CancellationToken cancellationToken)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        var encryptedCount = 0;

        for (var i = 0; i < instructions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var instr = instructions[i];

            if (settings.EncryptIntegers)
            {
                var intValue = ExtractInt32Value(instr);
                if (intValue.HasValue && !ShouldSkipInt32(intValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(intValue.Value), key, settings.Algorithm,
                        encryptedConstants, decryptInt32, ref encryptedCount);
                    continue;
                }
            }

            if (settings.EncryptLongs)
            {
                var longValue = ExtractInt64Value(instr);
                if (longValue.HasValue && !ShouldSkipInt64(longValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(longValue.Value), key, settings.Algorithm,
                        encryptedConstants, decryptInt64, ref encryptedCount);
                    continue;
                }
            }

            if (settings.EncryptFloats)
            {
                var floatValue = ExtractSingleValue(instr);
                if (floatValue.HasValue && !ShouldSkipSingle(floatValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(floatValue.Value), key, settings.Algorithm,
                        encryptedConstants, decryptSingle, ref encryptedCount);
                    continue;
                }
            }

            if (settings.EncryptDoubles)
            {
                var doubleValue = ExtractDoubleValue(instr);
                if (doubleValue.HasValue && !ShouldSkipDouble(doubleValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(doubleValue.Value), key, settings.Algorithm,
                        encryptedConstants, decryptDouble, ref encryptedCount);
                    continue;
                }
            }
        }

        // Fix branch targets and instruction offsets after modifications
        if (encryptedCount > 0)
        {
            body.SimplifyBranches();
            body.OptimizeBranches();

            if (body.InitLocals == false && body.Variables.Count > 0)
                body.InitLocals = true;

            body.UpdateInstructionOffsets();
        }

        return encryptedCount;
    }

    private static void EmitEncryptedConstant(
        IList<Instruction> instructions,
        ref int instructionIndex,
        byte[] rawBytes,
        byte[] key,
        EncryptionAlgorithm algorithm,
        List<byte[]> encryptedConstants,
        MethodDef decryptMethod,
        ref int encryptedCount)
    {
        var index = encryptedConstants.Count;
        encryptedConstants.Add(EncryptConstantBytes(rawBytes, key, algorithm, index));

        ObfuscatorHelpers.SetLdcI4(instructions[instructionIndex], index);
        instructions.Insert(instructionIndex + 1, Instruction.Create(OpCodes.Call, decryptMethod));
        instructionIndex++;
        encryptedCount++;
    }

    internal sealed class PendingFallback
    {
        private readonly ModuleDef _module;
        private readonly PipelineContext _context;
        private readonly TypeDef _decryptorType;
        private readonly byte[] _key;
        private readonly ConstantEncryptionSettings _settings;
        private readonly List<byte[]> _encryptedConstants;
        private readonly MethodDef _decryptInt32;
        private readonly MethodDef _decryptInt64;
        private readonly MethodDef _decryptSingle;
        private readonly MethodDef _decryptDouble;
        private readonly int _cctorPrefixCount;
        private readonly HashSet<MethodDef> _skippedMethods;

        public PendingFallback(
            ModuleDef module,
            PipelineContext context,
            TypeDef decryptorType,
            byte[] key,
            ConstantEncryptionSettings settings,
            List<byte[]> encryptedConstants,
            MethodDef decryptInt32,
            MethodDef decryptInt64,
            MethodDef decryptSingle,
            MethodDef decryptDouble,
            int cctorPrefixCount,
            HashSet<MethodDef> skippedMethods)
        {
            _module = module;
            _context = context;
            _decryptorType = decryptorType;
            _key = key;
            _settings = settings;
            _encryptedConstants = encryptedConstants;
            _decryptInt32 = decryptInt32;
            _decryptInt64 = decryptInt64;
            _decryptSingle = decryptSingle;
            _decryptDouble = decryptDouble;
            _cctorPrefixCount = cctorPrefixCount;
            _skippedMethods = skippedMethods;
        }

        public int EncryptDroppedMethods(IEnumerable<MethodDef> droppedMethods, CancellationToken cancellationToken)
        {
            var added = 0;
            foreach (var method in droppedMethods)
            {
                if (!_skippedMethods.Remove(method) || !method.HasBody)
                    continue;

                added += EncryptMethodConstants(
                    method,
                    _key,
                    _settings,
                    _encryptedConstants,
                    _decryptInt32,
                    _decryptInt64,
                    _decryptSingle,
                    _decryptDouble,
                    cancellationToken);
            }

            if (added > 0)
            {
                if (!_module.Types.Contains(_decryptorType))
                    RuntimeInjection.AddType(_context, _decryptorType);
                StoreEncryptedConstants(_module, _decryptorType, _encryptedConstants, _cctorPrefixCount);
            }

            return added;
        }
    }

    #region Value Extraction

    private static int? ExtractInt32Value(Instruction instr)
    {
        return instr.OpCode.Code switch
        {
            Code.Ldc_I4_M1 => -1,
            Code.Ldc_I4_0 => 0,
            Code.Ldc_I4_1 => 1,
            Code.Ldc_I4_2 => 2,
            Code.Ldc_I4_3 => 3,
            Code.Ldc_I4_4 => 4,
            Code.Ldc_I4_5 => 5,
            Code.Ldc_I4_6 => 6,
            Code.Ldc_I4_7 => 7,
            Code.Ldc_I4_8 => 8,
            Code.Ldc_I4_S => (sbyte)instr.Operand,
            Code.Ldc_I4 => (int)instr.Operand,
            _ => null
        };
    }

    private static long? ExtractInt64Value(Instruction instr)
    {
        if (instr.OpCode == OpCodes.Ldc_I8)
            return (long)instr.Operand;
        return null;
    }

    private static float? ExtractSingleValue(Instruction instr)
    {
        if (instr.OpCode == OpCodes.Ldc_R4)
            return (float)instr.Operand;
        return null;
    }

    private static double? ExtractDoubleValue(Instruction instr)
    {
        if (instr.OpCode == OpCodes.Ldc_R8)
            return (double)instr.Operand;
        return null;
    }

    #endregion

    #region Skip Logic

    private static bool ShouldSkipInt32(int value, ConstantEncryptionSettings settings)
    {
        // Math.Abs(int.MinValue) throws. That magnitude is above every int threshold.
        if (value == int.MinValue)
            return false;

        var magnitude = value < 0 ? -value : value;
        return magnitude < settings.IntegerThreshold;
    }

    private static bool ShouldSkipInt64(long value, ConstantEncryptionSettings settings)
    {
        // Math.Abs(long.MinValue) throws. That magnitude is above every long threshold.
        if (value == long.MinValue)
            return false;

        var magnitude = value < 0 ? -value : value;
        return magnitude < settings.LongThreshold;
    }

    private static bool ShouldSkipSingle(float value, ConstantEncryptionSettings settings)
    {
        if (!settings.SkipCommonFloats)
            return false;
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        return value == 0.0f || value == 1.0f || value == -1.0f;
    }

    private static bool ShouldSkipDouble(double value, ConstantEncryptionSettings settings)
    {
        if (!settings.SkipCommonDoubles)
            return false;
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        return value == 0.0 || value == 1.0 || value == -1.0;
    }

    #endregion

    #region Encryption

    private static byte[] EncryptConstantBytes(byte[] bytes, byte[] key, EncryptionAlgorithm algorithm, int index) =>
        algorithm switch
        {
            EncryptionAlgorithm.Xor => EncryptBytesXor(bytes, key, index),
            EncryptionAlgorithm.Aes256 => EncryptionHelper.EncryptBytes(bytes, key, algorithm),
            _ => throw new ArgumentException($"Unknown algorithm: {algorithm}")
        };

    internal static byte[] EncryptBytesXor(byte[] data, byte[] key, int index)
    {
        var result = new byte[data.Length];
        var salt = (byte)unchecked((index * 31) ^ (index >> 8));
        for (var i = 0; i < data.Length; i++)
        {
            var keyByte = key[(int)((uint)(i + index) % (uint)key.Length)];
            result[i] = (byte)(data[i] ^ keyByte ^ salt);
        }

        return result;
    }

    #endregion

    #region Decryptor Injection

    private static TypeDef CreateDecryptorType(
        ModuleDef module,
        byte[] key,
        EncryptionAlgorithm algorithm,
        out int cctorPrefixCount)
    {
        // Create internal static class for decryption
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<ConstantDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

        // Add key field
        var keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        // Add encrypted data field (byte[][])
        var byteArrayType = new SZArraySig(module.CorLibTypes.Byte);
        var dataField = new FieldDefUser(
            "_d",
            new FieldSig(new SZArraySig(byteArrayType)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(dataField);

        // Algorithm-aware decryptor: AES uses per-entry random IV; XOR mixes the constant index
        // into the keystream so identical/short constants never share a static many-time pad.
        var isAes = algorithm == EncryptionAlgorithm.Aes256;
        var bytesDecrypt = isAes
            ? DecryptorIl.CreateAesDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateIndexedXorDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);

        // Add decrypt methods for each type
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptInt32", module.CorLibTypes.Int32, "ToInt32", keyField, dataField, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptInt64", module.CorLibTypes.Int64, "ToInt64", keyField, dataField, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptSingle", module.CorLibTypes.Single, "ToSingle", keyField, dataField, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptDouble", module.CorLibTypes.Double, "ToDouble", keyField, dataField, bytesDecrypt, passIndex: !isAes));

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody { InitLocals = true };
        cctor.Body = cctorBody;
        DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, key);
        cctorPrefixCount = cctorBody.Instructions.Count;
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);

        return typeDef;
    }

    /// <summary>
    /// Emits a decrypt method of the form
    /// <c>static T Decrypt(int index) =&gt; BitConverter.To&lt;T&gt;(D(_d[index], _k[, index]), 0);</c>
    /// </summary>
    private static MethodDef CreateNumericDecryptMethod(
        ModuleDef module,
        string methodName,
        CorLibTypeSig returnType,
        string bitConverterMethod,
        FieldDef keyField,
        FieldDef dataField,
        MethodDef bytesDecrypt,
        bool passIndex)
    {
        var method = new MethodDefUser(
            methodName,
            MethodSig.CreateStatic(returnType, module.CorLibTypes.Int32),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody();
        method.Body = body;

        var bitConverterRef = FrameworkReferences.Type(module, "System", "BitConverter");
        var toValue = new MemberRefUser(
            module,
            bitConverterMethod,
            MethodSig.CreateStatic(returnType, new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.Int32),
            bitConverterRef);

        // return BitConverter.To<T>(D(_d[index], _k[, index]), 0);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, dataField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        if (passIndex)
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
        body.Instructions.Add(Instruction.CreateLdcI4(0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, toValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static void StoreEncryptedConstants(
        ModuleDef module,
        TypeDef decryptorType,
        List<byte[]> constants,
        int cctorPrefixCount)
    {
        var dataField = decryptorType.FindField("_d");
        var cctor = decryptorType.FindMethod(".cctor");

        if (cctor?.Body == null || dataField == null)
            throw new InvalidOperationException("Constant decryptor storage is missing; refusing to emit a broken assembly.");

        var body = cctor.Body;
        DecryptorIl.ResetRvaStorage(decryptorType, body, cctorPrefixCount);
        DecryptorIl.EmitByteArrayArray(body, module, dataField, constants);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
    }

    #endregion
}
