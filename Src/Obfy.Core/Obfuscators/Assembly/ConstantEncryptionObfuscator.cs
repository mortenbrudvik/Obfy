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

    /// <summary>
    /// Represents the type of a numeric constant.
    /// </summary>
    internal enum ConstantType { Int32, Int64, Single, Double }

    /// <summary>
    /// Represents an encrypted constant with its index, encrypted bytes, and type.
    /// </summary>
    internal record EncryptedConstant(int Index, byte[] EncryptedBytes, ConstantType Type);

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
            var encryptedConstants = new List<EncryptedConstant>();

            // Inject decryptor type with methods for each constant type
            var decryptorType = InjectDecryptorType(module, key, settings.Algorithm, out var cctorPrefixCount);
            RuntimeInjection.Register(context, decryptorType);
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

            // Store encrypted constants in the decryptor type
            StoreEncryptedConstants(decryptorType, encryptedConstants, cctorPrefixCount);

            if (skippedForVm is { Count: > 0 })
            {
                context.ConstantEncryptionFallback = new PendingFallback(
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
        List<EncryptedConstant> encryptedConstants,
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

            // Try Int32 constants
            if (settings.EncryptIntegers)
            {
                var intValue = ExtractInt32Value(instr);
                if (intValue.HasValue && !ShouldSkipInt32(intValue.Value, settings))
                {
                    var encrypted = EncryptInt32(intValue.Value, key, settings.Algorithm);
                    var index = encryptedConstants.Count;
                    encryptedConstants.Add(new EncryptedConstant(index, encrypted, ConstantType.Int32));

                    SetLdcI4(instr, index);
                    instructions.Insert(i + 1, Instruction.Create(OpCodes.Call, decryptInt32));
                    i++;
                    encryptedCount++;
                    continue;
                }
            }

            // Try Int64 constants
            if (settings.EncryptLongs)
            {
                var longValue = ExtractInt64Value(instr);
                if (longValue.HasValue && !ShouldSkipInt64(longValue.Value, settings))
                {
                    var encrypted = EncryptInt64(longValue.Value, key, settings.Algorithm);
                    var index = encryptedConstants.Count;
                    encryptedConstants.Add(new EncryptedConstant(index, encrypted, ConstantType.Int64));

                    SetLdcI4(instr, index);
                    instructions.Insert(i + 1, Instruction.Create(OpCodes.Call, decryptInt64));
                    i++;
                    encryptedCount++;
                    continue;
                }
            }

            // Try Single (float) constants
            if (settings.EncryptFloats)
            {
                var floatValue = ExtractSingleValue(instr);
                if (floatValue.HasValue && !ShouldSkipSingle(floatValue.Value, settings))
                {
                    var encrypted = EncryptSingle(floatValue.Value, key, settings.Algorithm);
                    var index = encryptedConstants.Count;
                    encryptedConstants.Add(new EncryptedConstant(index, encrypted, ConstantType.Single));

                    SetLdcI4(instr, index);
                    instructions.Insert(i + 1, Instruction.Create(OpCodes.Call, decryptSingle));
                    i++;
                    encryptedCount++;
                    continue;
                }
            }

            // Try Double constants
            if (settings.EncryptDoubles)
            {
                var doubleValue = ExtractDoubleValue(instr);
                if (doubleValue.HasValue && !ShouldSkipDouble(doubleValue.Value, settings))
                {
                    var encrypted = EncryptDouble(doubleValue.Value, key, settings.Algorithm);
                    var index = encryptedConstants.Count;
                    encryptedConstants.Add(new EncryptedConstant(index, encrypted, ConstantType.Double));

                    SetLdcI4(instr, index);
                    instructions.Insert(i + 1, Instruction.Create(OpCodes.Call, decryptDouble));
                    i++;
                    encryptedCount++;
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

    internal sealed class PendingFallback
    {
        private readonly TypeDef _decryptorType;
        private readonly byte[] _key;
        private readonly ConstantEncryptionSettings _settings;
        private readonly List<EncryptedConstant> _encryptedConstants;
        private readonly MethodDef _decryptInt32;
        private readonly MethodDef _decryptInt64;
        private readonly MethodDef _decryptSingle;
        private readonly MethodDef _decryptDouble;
        private readonly int _cctorPrefixCount;
        private readonly HashSet<MethodDef> _skippedMethods;

        public PendingFallback(
            TypeDef decryptorType,
            byte[] key,
            ConstantEncryptionSettings settings,
            List<EncryptedConstant> encryptedConstants,
            MethodDef decryptInt32,
            MethodDef decryptInt64,
            MethodDef decryptSingle,
            MethodDef decryptDouble,
            int cctorPrefixCount,
            HashSet<MethodDef> skippedMethods)
        {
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
                StoreEncryptedConstants(_decryptorType, _encryptedConstants, _cctorPrefixCount);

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

    private static byte[] EncryptInt32(int value, byte[] key, EncryptionAlgorithm algorithm)
    {
        var bytes = BitConverter.GetBytes(value);
        return EncryptionHelper.EncryptBytes(bytes, key, algorithm);
    }

    private static byte[] EncryptInt64(long value, byte[] key, EncryptionAlgorithm algorithm)
    {
        var bytes = BitConverter.GetBytes(value);
        return EncryptionHelper.EncryptBytes(bytes, key, algorithm);
    }

    private static byte[] EncryptSingle(float value, byte[] key, EncryptionAlgorithm algorithm)
    {
        var bytes = BitConverter.GetBytes(value);
        return EncryptionHelper.EncryptBytes(bytes, key, algorithm);
    }

    private static byte[] EncryptDouble(double value, byte[] key, EncryptionAlgorithm algorithm)
    {
        var bytes = BitConverter.GetBytes(value);
        return EncryptionHelper.EncryptBytes(bytes, key, algorithm);
    }

    #endregion

    #region Decryptor Injection

    private TypeDef InjectDecryptorType(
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

        // Algorithm-aware byte[] -> byte[] decryptor that inverts EncryptionHelper.EncryptBytes.
        // The four numeric decrypt methods below route the stored bytes through this, so the
        // runtime algorithm always matches the one used at build time (XOR or AES-256).
        var bytesDecrypt = algorithm == EncryptionAlgorithm.Aes256
            ? DecryptorIl.CreateAesDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateXorDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);

        // Add decrypt methods for each type
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptInt32", module.CorLibTypes.Int32, "ToInt32", keyField, dataField, bytesDecrypt));
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptInt64", module.CorLibTypes.Int64, "ToInt64", keyField, dataField, bytesDecrypt));
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptSingle", module.CorLibTypes.Single, "ToSingle", keyField, dataField, bytesDecrypt));
        typeDef.Methods.Add(CreateNumericDecryptMethod(module, "DecryptDouble", module.CorLibTypes.Double, "ToDouble", keyField, dataField, bytesDecrypt));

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

        module.Types.Add(typeDef);

        return typeDef;
    }

    /// <summary>
    /// Emits a decrypt method of the form
    /// <c>static T Decrypt(int index) =&gt; BitConverter.To&lt;T&gt;(bytesDecrypt(_d[index], _k), 0);</c>
    /// The stored bytes are decrypted through <paramref name="bytesDecrypt"/>, which honors the
    /// configured algorithm, then reinterpreted as the numeric type via BitConverter.
    /// </summary>
    private static MethodDef CreateNumericDecryptMethod(
        ModuleDef module,
        string methodName,
        CorLibTypeSig returnType,
        string bitConverterMethod,
        FieldDef keyField,
        FieldDef dataField,
        MethodDef bytesDecrypt)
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

        // return BitConverter.To<T>(D(_d[index], _k), 0);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, dataField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
        body.Instructions.Add(Instruction.CreateLdcI4(0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, toValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static void StoreEncryptedConstants(TypeDef decryptorType, List<EncryptedConstant> constants, int cctorPrefixCount)
    {
        var dataField = decryptorType.FindField("_d");
        var cctor = decryptorType.FindMethod(".cctor");

        if (cctor?.Body == null || dataField == null)
            throw new InvalidOperationException("Constant decryptor storage is missing; refusing to emit a broken assembly.");

        var module = decryptorType.Module;
        var body = cctor.Body;

        while (body.Instructions.Count > cctorPrefixCount)
            body.Instructions.RemoveAt(body.Instructions.Count - 1);

        // Initialize data array (byte[][])
        body.Instructions.Add(Instruction.CreateLdcI4(constants.Count));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, new SZArraySig(module.CorLibTypes.Byte).ToTypeDefOrRef()));

        foreach (var constant in constants)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Dup));
            body.Instructions.Add(Instruction.CreateLdcI4(constant.Index));

            // Create byte array for this constant
            body.Instructions.Add(Instruction.CreateLdcI4(constant.EncryptedBytes.Length));
            body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));

            // Fill the byte array
            for (int i = 0; i < constant.EncryptedBytes.Length; i++)
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Dup));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.CreateLdcI4(constant.EncryptedBytes[i]));
                body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));
            }

            body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, dataField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
    }

    #endregion

    #region Instruction Modification

    /// <summary>
    /// Modifies an instruction IN PLACE to become an ldc.i4 instruction.
    /// This preserves branch target references that point to this instruction.
    /// </summary>
    private static void SetLdcI4(Instruction instruction, int value)
    {
        switch (value)
        {
            case -1:
                instruction.OpCode = OpCodes.Ldc_I4_M1;
                instruction.Operand = null;
                break;
            case 0:
                instruction.OpCode = OpCodes.Ldc_I4_0;
                instruction.Operand = null;
                break;
            case 1:
                instruction.OpCode = OpCodes.Ldc_I4_1;
                instruction.Operand = null;
                break;
            case 2:
                instruction.OpCode = OpCodes.Ldc_I4_2;
                instruction.Operand = null;
                break;
            case 3:
                instruction.OpCode = OpCodes.Ldc_I4_3;
                instruction.Operand = null;
                break;
            case 4:
                instruction.OpCode = OpCodes.Ldc_I4_4;
                instruction.Operand = null;
                break;
            case 5:
                instruction.OpCode = OpCodes.Ldc_I4_5;
                instruction.Operand = null;
                break;
            case 6:
                instruction.OpCode = OpCodes.Ldc_I4_6;
                instruction.Operand = null;
                break;
            case 7:
                instruction.OpCode = OpCodes.Ldc_I4_7;
                instruction.Operand = null;
                break;
            case 8:
                instruction.OpCode = OpCodes.Ldc_I4_8;
                instruction.Operand = null;
                break;
            default:
                if (value >= sbyte.MinValue && value <= sbyte.MaxValue)
                {
                    instruction.OpCode = OpCodes.Ldc_I4_S;
                    instruction.Operand = (sbyte)value;
                }
                else
                {
                    instruction.OpCode = OpCodes.Ldc_I4;
                    instruction.Operand = value;
                }
                break;
        }
    }

    #endregion
}
