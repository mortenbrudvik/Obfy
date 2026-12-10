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
            // Generate encryption key and per-build index/salt masks for this assembly
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);
            var indexXor = GenerateNonZeroInt32();
            var saltSeed = GenerateNonZeroInt32();

            // Store encrypted constants
            var encryptedConstants = new List<byte[]>();

            // Build decryptor type with methods for each constant type; defer .cctor key emission
            // and adding to module until at least one constant is encrypted so 0-item runs leave no dead decryptor.
            var decryptorType = CreateDecryptorType(
                module, settings.Algorithm, saltSeed, out var keyField, out var indexXorField);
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
                        indexXor,
                        saltSeed,
                        encryptedConstants,
                        decryptInt32,
                        decryptInt64,
                        decryptSingle,
                        decryptDouble,
                        context,
                        cancellationToken);
                }
            }

            var cctorPrefixCount = 0;
            var cctorPrefixLocalCount = 0;

            if (encryptedConstants.Count > 0)
            {
                var bridgeSecret = context.IntegrityBridgeSecret;
                var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
                var cctor = InitializeDecryptorCctor(
                    module, decryptorType, keyField, indexXorField, embeddedKey, indexXor,
                    out cctorPrefixCount, out cctorPrefixLocalCount);
                if (bridgeSecret is { Length: 32 })
                    context.IntegrityBoundKeyFields.Add((cctor, keyField));

                RuntimeInjection.AddType(context, decryptorType);
                StoreEncryptedConstants(module, decryptorType, encryptedConstants, cctorPrefixCount, cctorPrefixLocalCount);
            }
            else if (skippedForVm is { Count: > 0 })
            {
                // Fallback only runs at P24 (after AntiTamper P22), so keep realKey unmasked.
                InitializeDecryptorCctor(
                    module, decryptorType, keyField, indexXorField, key, indexXor,
                    out cctorPrefixCount, out cctorPrefixLocalCount);
            }

            if (skippedForVm is { Count: > 0 })
            {
                context.ConstantEncryptionFallback = new PendingFallback(
                    module,
                    context,
                    decryptorType,
                    keyField,
                    key,
                    settings,
                    indexXor,
                    saltSeed,
                    encryptedConstants,
                    decryptInt32,
                    decryptInt64,
                    decryptSingle,
                    decryptDouble,
                    cctorPrefixCount,
                    cctorPrefixLocalCount,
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

    private static int GenerateNonZeroInt32()
    {
        int value;
        do
        {
            value = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        }
        while (value == 0);
        return value;
    }

    private static int EncryptMethodConstants(
        MethodDef method,
        byte[] key,
        ConstantEncryptionSettings settings,
        int indexXor,
        int saltSeed,
        List<byte[]> encryptedConstants,
        MethodDef decryptInt32,
        MethodDef decryptInt64,
        MethodDef decryptSingle,
        MethodDef decryptDouble,
        PipelineContext context,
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
                if (IsStringDecryptorIndexLoad(instructions, i, context))
                    continue;

                var intValue = ExtractInt32Value(instr);
                if (intValue.HasValue && !ShouldSkipInt32(intValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(intValue.Value), key, settings.Algorithm,
                        indexXor, saltSeed, encryptedConstants, decryptInt32, ref encryptedCount);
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
                        indexXor, saltSeed, encryptedConstants, decryptInt64, ref encryptedCount);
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
                        indexXor, saltSeed, encryptedConstants, decryptSingle, ref encryptedCount);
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
                        indexXor, saltSeed, encryptedConstants, decryptDouble, ref encryptedCount);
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
        int indexXor,
        int saltSeed,
        List<byte[]> encryptedConstants,
        MethodDef decryptMethod,
        ref int encryptedCount)
    {
        var index = encryptedConstants.Count;
        encryptedConstants.Add(EncryptConstantBytes(rawBytes, key, algorithm, index, saltSeed));

        ObfuscatorHelpers.SetLdcI4(instructions[instructionIndex], index ^ indexXor);
        instructions.Insert(instructionIndex + 1, Instruction.Create(OpCodes.Call, decryptMethod));
        instructionIndex++;
        encryptedCount++;
    }

    private static bool IsStringDecryptorIndexLoad(
        IList<Instruction> instructions,
        int index,
        PipelineContext context)
    {
        if (index + 1 >= instructions.Count)
            return false;

        var next = instructions[index + 1];
        if (next.OpCode.Code != Code.Call || next.Operand is not IMethod method)
            return false;

        if (method.DeclaringType is not TypeDef declaringType)
            return false;

        return declaringType.Namespace.String == "Obfy.Runtime" &&
               declaringType.Name.String == "<StringDecryptor>" &&
               RuntimeInjection.IsInjectedHelper(context, declaringType);
    }

    internal sealed class PendingFallback
    {
        private readonly ModuleDef _module;
        private readonly PipelineContext _context;
        private readonly TypeDef _decryptorType;
        private readonly FieldDef _keyField;
        private readonly byte[] _key;
        private readonly ConstantEncryptionSettings _settings;
        private readonly int _indexXor;
        private readonly int _saltSeed;
        private readonly List<byte[]> _encryptedConstants;
        private readonly MethodDef _decryptInt32;
        private readonly MethodDef _decryptInt64;
        private readonly MethodDef _decryptSingle;
        private readonly MethodDef _decryptDouble;
        private readonly int _cctorPrefixCount;
        private readonly int _cctorPrefixLocalCount;
        private readonly HashSet<MethodDef> _skippedMethods;

        public PendingFallback(
            ModuleDef module,
            PipelineContext context,
            TypeDef decryptorType,
            FieldDef keyField,
            byte[] key,
            ConstantEncryptionSettings settings,
            int indexXor,
            int saltSeed,
            List<byte[]> encryptedConstants,
            MethodDef decryptInt32,
            MethodDef decryptInt64,
            MethodDef decryptSingle,
            MethodDef decryptDouble,
            int cctorPrefixCount,
            int cctorPrefixLocalCount,
            HashSet<MethodDef> skippedMethods)
        {
            _module = module;
            _context = context;
            _decryptorType = decryptorType;
            _keyField = keyField;
            _key = key;
            _settings = settings;
            _indexXor = indexXor;
            _saltSeed = saltSeed;
            _encryptedConstants = encryptedConstants;
            _decryptInt32 = decryptInt32;
            _decryptInt64 = decryptInt64;
            _decryptSingle = decryptSingle;
            _decryptDouble = decryptDouble;
            _cctorPrefixCount = cctorPrefixCount;
            _cctorPrefixLocalCount = cctorPrefixLocalCount;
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
                    _indexXor,
                    _saltSeed,
                    _encryptedConstants,
                    _decryptInt32,
                    _decryptInt64,
                    _decryptSingle,
                    _decryptDouble,
                    _context,
                    cancellationToken);
            }

            if (added > 0)
            {
                var cctorBody = _decryptorType.FindMethod(".cctor")?.Body;
                var trailingUnmask = cctorBody is not null
                    ? DecryptorIl.ExtractTrailingUnmask(cctorBody, _cctorPrefixCount, _keyField)
                    : null;
                if (!_module.Types.Contains(_decryptorType))
                    RuntimeInjection.AddType(_context, _decryptorType);
                StoreEncryptedConstants(
                    _module, _decryptorType, _encryptedConstants, _cctorPrefixCount, _cctorPrefixLocalCount);
                if (trailingUnmask is { } unmask && cctorBody is not null)
                    DecryptorIl.AppendUnmaskBeforeRet(cctorBody, unmask.LoadKey, unmask.CallUnmask);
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
            Code.Ldc_I4_S => instr.Operand switch
            {
                sbyte sb => sb,
                byte b => unchecked((sbyte)b),
                short s => s,
                ushort us => us,
                int i => i,
                IConvertible conv => TryConvertToInt32(conv),
                _ => (int?)null
            },
            Code.Ldc_I4 => instr.Operand switch
            {
                int i => i,
                sbyte sb => sb,
                byte b => b,
                short s => s,
                ushort us => us,
                uint ui => unchecked((int)ui),
                IConvertible conv => TryConvertToInt32(conv),
                _ => (int?)null
            },
            _ => null
        };
    }

    private static int? TryConvertToInt32(IConvertible convertible)
    {
        try
        {
            return convertible.ToInt32(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
        {
            return null;
        }
    }

    private static long? ExtractInt64Value(Instruction instr)
    {
        if (instr.OpCode.Code != Code.Ldc_I8)
            return null;

        return instr.Operand switch
        {
            long l => l,
            ulong ul => unchecked((long)ul),
            int i => i,
            uint ui => ui,
            short s => s,
            ushort us => us,
            sbyte sb => sb,
            byte b => b,
            _ => null
        };
    }

    private static float? ExtractSingleValue(Instruction instr)
    {
        if (instr.OpCode.Code == Code.Ldc_R4 && instr.Operand is float f)
            return f;
        return null;
    }

    private static double? ExtractDoubleValue(Instruction instr)
    {
        if (instr.OpCode.Code == Code.Ldc_R8 && instr.Operand is double d)
            return d;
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
        // Preserve negative zero (-0.0f) while skipping +0.0f, 1.0f, -1.0f.
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        return BitConverter.SingleToInt32Bits(value) == 0 || value == 1.0f || value == -1.0f;
    }

    private static bool ShouldSkipDouble(double value, ConstantEncryptionSettings settings)
    {
        if (!settings.SkipCommonDoubles)
            return false;
        // Preserve negative zero (-0.0) while skipping +0.0, 1.0, -1.0.
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        return BitConverter.DoubleToInt64Bits(value) == 0 || value == 1.0 || value == -1.0;
    }

    #endregion

    #region Encryption

    private static byte[] EncryptConstantBytes(
        byte[] bytes, byte[] key, EncryptionAlgorithm algorithm, int index, int saltSeed) =>
        algorithm switch
        {
            EncryptionAlgorithm.Xor => EncryptBytesXor(bytes, key, index, saltSeed),
            EncryptionAlgorithm.Aes256 => EncryptionHelper.EncryptBytes(bytes, key, algorithm),
            _ => throw new ArgumentException($"Unknown algorithm: {algorithm}")
        };

    internal static byte[] EncryptBytesXor(byte[] data, byte[] key, int index, int saltSeed = 0)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length == 0)
            throw new ArgumentException("Encryption key must not be empty.", nameof(key));

        var result = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            unchecked
            {
                var k0 = (uint)key[(int)(((uint)i + (uint)index) % (uint)key.Length)];
                var k1 = (uint)key[(int)(((uint)i + (uint)(index * 7) + 13u) % (uint)key.Length)];
                var s = (uint)saltSeed ^ (uint)(index * 0x9E3779B9u) ^ (uint)(i * 0x85EBCA6Bu);
                s += k0 ^ (k1 << 8);
                s ^= s >> 15;
                s *= 0x85EBCA6Bu;
                s ^= s >> 13;
                s += (uint)saltSeed >> 7;
                s *= 0xC2B2AE35u;
                s ^= s >> 16;
                var ks = (byte)(s ^ (s >> 8));
                result[i] = (byte)(data[i] ^ ks);
            }
        }

        return result;
    }

    #endregion

    #region Decryptor Injection

    private static TypeDef CreateDecryptorType(
        ModuleDef module,
        EncryptionAlgorithm algorithm,
        int saltSeed,
        out FieldDef keyField,
        out FieldDef indexXorField)
    {
        // Create internal static class for decryption
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<ConstantDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

        // Add key field
        keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        indexXorField = new FieldDefUser(
            "_x",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(indexXorField);

        // Add encrypted data field (byte[][])
        var byteArrayType = new SZArraySig(module.CorLibTypes.Byte);
        var dataField = new FieldDefUser(
            "_d",
            new FieldSig(new SZArraySig(byteArrayType)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(dataField);

        // Per-index decrypted value caches and initialization bitmask (allocated in .cctor).
        var maskField = new FieldDefUser(
            "_cm",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        var intCacheField = new FieldDefUser(
            "_ci",
            new FieldSig(new SZArraySig(module.CorLibTypes.Int32)),
            FieldAttributes.Private | FieldAttributes.Static);
        var longCacheField = new FieldDefUser(
            "_cl",
            new FieldSig(new SZArraySig(module.CorLibTypes.Int64)),
            FieldAttributes.Private | FieldAttributes.Static);
        var floatCacheField = new FieldDefUser(
            "_cf",
            new FieldSig(new SZArraySig(module.CorLibTypes.Single)),
            FieldAttributes.Private | FieldAttributes.Static);
        var doubleCacheField = new FieldDefUser(
            "_cd",
            new FieldSig(new SZArraySig(module.CorLibTypes.Double)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(maskField);
        typeDef.Fields.Add(intCacheField);
        typeDef.Fields.Add(longCacheField);
        typeDef.Fields.Add(floatCacheField);
        typeDef.Fields.Add(doubleCacheField);

        // Algorithm-aware decryptor: AES uses per-entry random IV; XOR mixes the constant index
        // and per-build saltSeed via a 32-bit ARX function so identical/short constants never share a static pad.
        var isAes = algorithm == EncryptionAlgorithm.Aes256;
        var bytesDecrypt = isAes
            ? DecryptorIl.CreateAesDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateIndexedXorDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static, saltSeed);
        typeDef.Methods.Add(bytesDecrypt);

        // Add decrypt methods for each type
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptInt32", module.CorLibTypes.Int32, "ToInt32",
            keyField, indexXorField, dataField, intCacheField, maskField, OpCodes.Ldelem_I4, OpCodes.Stelem_I4, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptInt64", module.CorLibTypes.Int64, "ToInt64",
            keyField, indexXorField, dataField, longCacheField, maskField, OpCodes.Ldelem_I8, OpCodes.Stelem_I8, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptSingle", module.CorLibTypes.Single, "ToSingle",
            keyField, indexXorField, dataField, floatCacheField, maskField, OpCodes.Ldelem_R4, OpCodes.Stelem_R4, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptDouble", module.CorLibTypes.Double, "ToDouble",
            keyField, indexXorField, dataField, doubleCacheField, maskField, OpCodes.Ldelem_R8, OpCodes.Stelem_R8, bytesDecrypt, passIndex: !isAes));

        return typeDef;
    }

    private static MethodDef InitializeDecryptorCctor(
        ModuleDef module,
        TypeDef typeDef,
        FieldDef keyField,
        FieldDef indexXorField,
        byte[] embeddedKey,
        int indexXor,
        out int cctorPrefixCount,
        out int cctorPrefixLocalCount)
    {
        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody { InitLocals = true };
        cctor.Body = cctorBody;
        DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, embeddedKey);
        cctorBody.Instructions.Add(Instruction.CreateLdcI4(indexXor));
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stsfld, indexXorField));
        cctorPrefixCount = cctorBody.Instructions.Count;
        cctorPrefixLocalCount = cctorBody.Variables.Count;
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);
        return cctor;
    }

    /// <summary>
    /// Emits a cached decrypt method of the form:
    /// index = arg0 ^ _x;
    /// if (_cm[index] != 0) return _cache[index];
    /// value = BitConverter.To&lt;T&gt;(D(_d[index], _k[, index]), 0);
    /// _cache[index] = value; VolatileWrite(_cm, index, 1); return value;
    /// </summary>
    private static MethodDef CreateNumericDecryptMethod(
        ModuleDef module,
        string methodName,
        CorLibTypeSig returnType,
        string bitConverterMethod,
        FieldDef keyField,
        FieldDef indexXorField,
        FieldDef dataField,
        FieldDef cacheField,
        FieldDef maskField,
        OpCode ldElemOp,
        OpCode stElemOp,
        MethodDef bytesDecrypt,
        bool passIndex)
    {
        var method = new MethodDefUser(
            methodName,
            MethodSig.CreateStatic(returnType, module.CorLibTypes.Int32),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var indexLocal = new Local(module.CorLibTypes.Int32);
        var valueLocal = new Local(returnType);
        body.Variables.Add(indexLocal);
        body.Variables.Add(valueLocal);

        var bitConverterRef = FrameworkReferences.Type(module, "System", "BitConverter");
        var toValue = new MemberRefUser(
            module,
            bitConverterMethod,
            MethodSig.CreateStatic(returnType, new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.Int32),
            bitConverterRef);

        var byteTypeRef = module.CorLibTypes.Byte.TypeDefOrRef;
        var missLabel = Instruction.Create(OpCodes.Ldsfld, dataField);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, indexXorField));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, indexLocal));

        // Volatile-acquire check on _cm[index]: ensures _cache[index] write is visible before reading.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, maskField));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, missLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, maskField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelema, byteTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, missLabel));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, cacheField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(ldElemOp));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // Cache miss: decrypt, store into typed cache first, then release-publish via volatile _cm[index] = 1.
        body.Instructions.Add(missLabel); // ldsfld _d
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        if (passIndex)
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
        body.Instructions.Add(Instruction.CreateLdcI4(0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, toValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, valueLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, cacheField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, valueLocal));
        body.Instructions.Add(Instruction.Create(stElemOp));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, maskField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelema, byteTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stind_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, valueLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static void StoreEncryptedConstants(
        ModuleDef module,
        TypeDef decryptorType,
        List<byte[]> constants,
        int cctorPrefixCount,
        int cctorPrefixLocalCount)
    {
        var dataField = decryptorType.FindField("_d");
        var cctor = decryptorType.FindMethod(".cctor");

        if (cctor?.Body == null || dataField == null)
            throw new InvalidOperationException("Constant decryptor storage is missing; refusing to emit a broken assembly.");

        var body = cctor.Body;
        DecryptorIl.ResetRvaStorage(decryptorType, body, cctorPrefixCount, cctorPrefixLocalCount);
        DecryptorIl.EmitByteArrayArray(body, module, dataField, constants);
        EmitArrayFieldInit(body, decryptorType.FindField("_cm"), module.CorLibTypes.Byte.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_ci"), module.CorLibTypes.Int32.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_cl"), module.CorLibTypes.Int64.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_cf"), module.CorLibTypes.Single.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_cd"), module.CorLibTypes.Double.TypeDefOrRef, constants.Count);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
    }

    private static void EmitArrayFieldInit(CilBody body, FieldDef? field, ITypeDefOrRef elementType, int length)
    {
        if (field == null)
            return;

        body.Instructions.Add(Instruction.CreateLdcI4(length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, elementType));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, field));
    }

    #endregion
}
