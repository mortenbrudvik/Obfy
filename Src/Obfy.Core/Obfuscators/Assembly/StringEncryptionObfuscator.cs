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
/// Encrypts string literals in .NET assemblies.
/// </summary>
public class StringEncryptionObfuscator : IObfuscator
{
    private readonly ILogger<StringEncryptionObfuscator> _logger;

    public StringEncryptionObfuscator(ILogger<StringEncryptionObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "StringEncryption";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.StringEncryption;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.StringEncryption.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.StringEncryption;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting string encryption with algorithm {Algorithm}", settings.Algorithm);

        try
        {
            var skipVirtualized = VirtualizationObfuscator.IsActive(context.Settings)
                ? VirtualizationObfuscator.SelectSet(context)
                : null;
            var skippedForVm = skipVirtualized is { Count: > 0 } ? new HashSet<MethodDef>() : null;

            if (settings.InlineStrings)
            {
                return Task.FromResult(ObfuscateInlineStrings(
                    module, context, settings, stats, skipVirtualized, skippedForVm, cancellationToken));
            }

            // Generate encryption key for this assembly
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);
            var variantParams = GenerateVariantParams(3);

            // Store key and encrypted strings for decryptor injection (deduplicated per literal)
            var encryptedStrings = new List<byte[]>();
            var stringIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
            var cursor = new VariantCursor();

            // Build decryptor type with several entry points so a single Decrypt(int) is not a
            // decompiler signature for every string. Defer .cctor key emission and adding to module
            // until count > 0 (or fallback registration) so unused runs leave no dead decryptor.
            var decryptorType = CreateDecryptorType(
                module,
                settings.Algorithm,
                variantParams,
                settings.CacheStrings,
                useSiteSalt: true,
                out var keyField,
                out var indexXorFields,
                out var decryptVariants);
            if (decryptVariants.Count == 0)
                throw new InvalidOperationException("String decryptor was not injected.");

            foreach (var type in module.GetTypes())
            {
                if (RuntimeInjection.IsInjectedHelper(context, type))
                    continue;
                if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.Strings, context.Warnings))
                    continue;

                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.Strings, context.Warnings))
                        continue;

                    if (skipVirtualized is not null && skipVirtualized.Contains(method))
                    {
                        skippedForVm?.Add(method);
                        continue;
                    }

                    if (settings.EncryptConstantStrings)
                    {
                        stats.StringsEncrypted += EncryptMethodStrings(
                            method,
                            key,
                            settings,
                            encryptedStrings,
                            stringIndexMap,
                            decryptVariants,
                            cursor,
                            cancellationToken);
                    }
                }
            }

            var encryptedResources = settings.EncryptResourceStrings
                && EncryptResourceStrings(module, decryptorType, key, settings, stats, context);

            var cctorPrefixCount = 0;
            var cctorPrefixLocalCount = 0;

            if (encryptedStrings.Count > 0 || encryptedResources)
            {
                var bridgeSecret = context.IntegrityBridgeSecret;
                var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
                var cctor = InitializeDecryptorCctor(
                    module,
                    decryptorType,
                    keyField,
                    embeddedKey,
                    variantParams,
                    indexXorFields,
                    out cctorPrefixCount,
                    out cctorPrefixLocalCount);
                if (bridgeSecret is { Length: 32 })
                    context.IntegrityBoundKeyFields.Add((cctor, keyField));

                RuntimeInjection.AddType(context, decryptorType);
                StoreEncryptedStrings(module, decryptorType, encryptedStrings, cctorPrefixCount, cctorPrefixLocalCount);
            }
            else if (skippedForVm is { Count: > 0 } && settings.EncryptConstantStrings)
            {
                // Fallback only runs at P24 (after AntiTamper P22), so keep realKey unmasked.
                InitializeDecryptorCctor(
                    module,
                    decryptorType,
                    keyField,
                    key,
                    variantParams,
                    indexXorFields,
                    out cctorPrefixCount,
                    out cctorPrefixLocalCount);
            }

            if (skippedForVm is { Count: > 0 } && settings.EncryptConstantStrings)
            {
                context.StringEncryptionFallback = new PendingFallback(
                    module,
                    context,
                    decryptorType,
                    keyField,
                    key,
                    settings,
                    encryptedStrings,
                    stringIndexMap,
                    decryptVariants,
                    cursor,
                    cctorPrefixCount,
                    cctorPrefixLocalCount,
                    skippedForVm);
            }

            _logger.LogInformation("Encrypted {Count} strings", stats.StringsEncrypted);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("String encryption failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"String encryption failed: {ex.Message}", ex));
        }
    }

    private ObfuscationResult ObfuscateInlineStrings(
        ModuleDef module,
        PipelineContext context,
        StringEncryptionSettings settings,
        ObfuscationStatistics stats,
        IReadOnlySet<MethodDef>? skipVirtualized,
        HashSet<MethodDef>? skippedForVm,
        CancellationToken cancellationToken)
    {
        var inlinePool = new InlineStringPool(module, context);

        foreach (var type in module.GetTypes().ToList())
        {
            if (RuntimeInjection.IsInjectedHelper(context, type))
                continue;
            if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.Strings, context.Warnings))
                continue;

            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.Strings, context.Warnings))
                    continue;

                if (skipVirtualized is not null && skipVirtualized.Contains(method))
                {
                    skippedForVm?.Add(method);
                    continue;
                }

                if (settings.EncryptConstantStrings)
                {
                    stats.StringsEncrypted += EncryptMethodStringsInline(
                        method,
                        settings,
                        inlinePool,
                        cancellationToken);
                }
            }
        }

        if (settings.EncryptResourceStrings && HasEncryptableResourceFiles(module))
        {
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);
            var variantParams = GenerateVariantParams(1);
            var decryptorType = CreateDecryptorType(
                module,
                settings.Algorithm,
                variantParams,
                settings.CacheStrings,
                useSiteSalt: true,
                out var keyField,
                out var indexXorFields,
                out _);

            if (EncryptResourceStrings(module, decryptorType, key, settings, stats, context))
            {
                var bridgeSecret = context.IntegrityBridgeSecret;
                var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
                var cctor = InitializeDecryptorCctor(
                    module,
                    decryptorType,
                    keyField,
                    embeddedKey,
                    variantParams,
                    indexXorFields,
                    out var cctorPrefixCount,
                    out var cctorPrefixLocalCount);
                if (bridgeSecret is { Length: 32 })
                    context.IntegrityBoundKeyFields.Add((cctor, keyField));

                RuntimeInjection.AddType(context, decryptorType);
                StoreEncryptedStrings(module, decryptorType, new List<byte[]>(), cctorPrefixCount, cctorPrefixLocalCount);
            }
        }

        if (skippedForVm is { Count: > 0 } && settings.EncryptConstantStrings)
        {
            context.StringEncryptionFallback = new PendingFallback(
                module,
                context,
                settings,
                inlinePool,
                skippedForVm);
        }

        _logger.LogInformation("Encrypted {Count} strings (inline mode)", stats.StringsEncrypted);
        return ObfuscationResult.Successful(stats);
    }

    private static bool HasEncryptableResourceFiles(ModuleDef module)
    {
        foreach (var resource in module.Resources)
        {
            if (resource is not EmbeddedResource embedded)
                continue;
            var name = embedded.Name.String;
            if (name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int EncryptMethodStringsInline(
        MethodDef method,
        StringEncryptionSettings settings,
        InlineStringPool inlinePool,
        CancellationToken cancellationToken)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        var encryptedCount = 0;

        for (var i = 0; i < instructions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (instructions[i].OpCode != OpCodes.Ldstr)
                continue;

            var originalString = instructions[i].Operand as string;
            if (string.IsNullOrEmpty(originalString))
                continue;

            if (originalString.Length < settings.MinStringLength)
                continue;

            var decoderMethod = inlinePool.GetOrCreateDecoder(originalString);
            instructions[i].OpCode = OpCodes.Call;
            instructions[i].Operand = decoderMethod;
            encryptedCount++;
        }

        if (encryptedCount > 0)
        {
            body.SimplifyBranches();
            body.OptimizeBranches();

            if (!body.InitLocals && body.Variables.Count > 0)
                body.InitLocals = true;

            body.UpdateInstructionOffsets();
        }

        return encryptedCount;
    }

    internal sealed class InlineStringPool
    {
        private const int BucketCount = 4;
        private const int UnrollThreshold = 24;

        private readonly ModuleDef _module;
        private readonly PipelineContext _context;
        private readonly TypeDef?[] _buckets = new TypeDef?[BucketCount];
        private readonly Dictionary<string, MethodDef> _decoders = new(StringComparer.Ordinal);
        private readonly MemberRefUser _stringCharArrayCtor;
        private readonly ITypeDefOrRef _charTypeRef;
        private int _nextId;

        public InlineStringPool(ModuleDef module, PipelineContext context)
        {
            _module = module;
            _context = context;
            _charTypeRef = module.CorLibTypes.Char.TypeDefOrRef;
            _stringCharArrayCtor = new MemberRefUser(
                module,
                ".ctor",
                MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Char)),
                module.CorLibTypes.String.TypeDefOrRef);
        }

        public MethodDef GetOrCreateDecoder(string value)
        {
            if (_decoders.TryGetValue(value, out var existing))
                return existing;

            var id = _nextId++;
            var bucket = GetOrCreateBucket(id % BucketCount);
            var method = CreateDecoderMethod(id, value);
            bucket.Methods.Add(method);
            _decoders[value] = method;
            return method;
        }

        private TypeDef GetOrCreateBucket(int bucketIndex)
        {
            var bucket = _buckets[bucketIndex];
            if (bucket is not null)
            {
                if (!_module.Types.Contains(bucket))
                    RuntimeInjection.AddType(_context, bucket, RuntimeHelperOptions.Default);
                return bucket;
            }

            bucket = new TypeDefUser(
                "Obfy.Runtime",
                $"<StrInline{bucketIndex}>",
                _module.CorLibTypes.Object.TypeDefOrRef)
            {
                Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
            };

            _buckets[bucketIndex] = bucket;
            RuntimeInjection.AddType(_context, bucket, RuntimeHelperOptions.Default);
            return bucket;
        }

        private MethodDef CreateDecoderMethod(int id, string value)
        {
            var method = new MethodDefUser(
                $"<S{id}>",
                MethodSig.CreateStatic(_module.CorLibTypes.String),
                MethodAttributes.Assembly | MethodAttributes.Static);

            var body = new CilBody
            {
                InitLocals = true,
                KeepOldMaxStack = false,
                MaxStack = 8
            };
            method.Body = body;

            var len = value.Length;
            var arrLocal = new Local(new SZArraySig(_module.CorLibTypes.Char));
            body.Variables.Add(arrLocal);

            var k0 = RandomNonZeroUInt16();
            var k1 = (ushort)(RandomNumberGenerator.GetInt32(0x10000) | 1);

            body.Instructions.Add(Instruction.CreateLdcI4(len));
            body.Instructions.Add(Instruction.Create(OpCodes.Newarr, _charTypeRef));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, arrLocal));

            var order = CreateShuffledOrder(len);

            if (len <= UnrollThreshold)
            {
                for (var p = 0; p < len; p++)
                {
                    var idx = order[p];
                    var mask = unchecked((ushort)(k0 + idx * k1));
                    var encoded = (ushort)(value[idx] ^ mask);

                    body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
                    body.Instructions.Add(Instruction.CreateLdcI4(idx));
                    body.Instructions.Add(Instruction.CreateLdcI4(encoded));
                    body.Instructions.Add(Instruction.CreateLdcI4(k0));
                    body.Instructions.Add(Instruction.CreateLdcI4(idx));
                    body.Instructions.Add(Instruction.CreateLdcI4(k1));
                    body.Instructions.Add(Instruction.Create(OpCodes.Mul));
                    body.Instructions.Add(Instruction.Create(OpCodes.Add));
                    body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                    body.Instructions.Add(Instruction.Create(OpCodes.Conv_U2));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I2));
                }
            }
            else
            {
                var iLocal = new Local(_module.CorLibTypes.Int32);
                body.Variables.Add(iLocal);

                for (var p = 0; p < len; p++)
                {
                    var idx = order[p];
                    var mask = unchecked((ushort)(k0 + idx * k1));
                    var encoded = (ushort)(value[idx] ^ mask);

                    body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
                    body.Instructions.Add(Instruction.CreateLdcI4(idx));
                    body.Instructions.Add(Instruction.CreateLdcI4(encoded));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I2));
                }

                var loopHead = Instruction.Create(OpCodes.Ldloc, arrLocal);
                var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);

                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

                body.Instructions.Add(loopHead);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U2));
                body.Instructions.Add(Instruction.CreateLdcI4(k0));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(k1));
                body.Instructions.Add(Instruction.Create(OpCodes.Mul));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_U2));
                body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I2));

                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

                body.Instructions.Add(loopCheck);
                body.Instructions.Add(Instruction.CreateLdcI4(len));
                body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopHead));
            }

            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Newobj, _stringCharArrayCtor));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            body.UpdateInstructionOffsets();
            return method;
        }

        private static ushort RandomNonZeroUInt16()
        {
            ushort value;
            do
            {
                value = (ushort)RandomNumberGenerator.GetInt32(0x10000);
            }
            while (value == 0);
            return value;
        }

        private static int[] CreateShuffledOrder(int length)
        {
            var order = new int[length];
            for (var i = 0; i < length; i++)
                order[i] = i;

            for (var i = length - 1; i > 0; i--)
            {
                var j = RandomNumberGenerator.GetInt32(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }

            return order;
        }
    }

    private static (int XorKey, int Offset)[] GenerateVariantParams(int count)
    {
        var result = new (int XorKey, int Offset)[count];
        var usedXors = new HashSet<int>();
        var usedOffsets = new HashSet<int>();

        for (var i = 0; i < count; i++)
        {
            int xorKey;
            do
            {
                xorKey = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4)) | 1;
            }
            while (xorKey == 0 || !usedXors.Add(xorKey));

            int offset;
            do
            {
                offset = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
            }
            while (offset == 0 || offset == xorKey || !usedOffsets.Add(offset));

            result[i] = (xorKey, offset);
        }

        return result;
    }

    private static byte[] EncryptStringBytes(string plainText, byte[] key, EncryptionAlgorithm algorithm) =>
        algorithm == EncryptionAlgorithm.Xor
            ? EncryptionHelper.EncryptSaltedXor(plainText, key)
            : EncryptionHelper.Encrypt(plainText, key, algorithm);

    private static int EncryptMethodStrings(
        MethodDef method,
        byte[] key,
        StringEncryptionSettings settings,
        List<byte[]> encryptedStrings,
        Dictionary<string, int> stringIndexMap,
        IReadOnlyList<DecryptVariant> decryptVariants,
        VariantCursor cursor,
        CancellationToken cancellationToken)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        var encryptedCount = 0;

        for (var i = 0; i < instructions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (instructions[i].OpCode != OpCodes.Ldstr)
                continue;

            var originalString = instructions[i].Operand as string;
            if (string.IsNullOrEmpty(originalString))
                continue;

            if (originalString.Length < settings.MinStringLength)
                continue;

            if (!stringIndexMap.TryGetValue(originalString, out var index))
            {
                var encrypted = EncryptStringBytes(originalString, key, settings.Algorithm);
                index = encryptedStrings.Count;
                encryptedStrings.Add(encrypted);
                stringIndexMap[originalString] = index;
            }

            var variantIndex = (int)(unchecked((uint)cursor.NextIndex++) % (uint)decryptVariants.Count);
            var variant = decryptVariants[variantIndex];
            int siteSalt;
            int encodedIndex;
            do
            {
                siteSalt = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
                encodedIndex = unchecked((index + variant.Offset) ^ variant.XorKey ^ siteSalt);
            }
            while (siteSalt == 0 || encodedIndex == index);

            var originalInstr = instructions[i];
            ObfuscatorHelpers.SetLdcI4(originalInstr, encodedIndex);
            instructions.Insert(i + 1, Instruction.CreateLdcI4(siteSalt));
            instructions.Insert(i + 2, Instruction.Create(OpCodes.Call, variant.Method));
            i += 2;
            encryptedCount++;
        }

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

    internal readonly record struct DecryptVariant(MethodDef Method, int XorKey, int Offset);

    internal sealed class VariantCursor
    {
        public int NextIndex;
    }

    internal sealed class PendingFallback
    {
        private readonly ModuleDef _module;
        private readonly PipelineContext _context;
        private readonly TypeDef? _decryptorType;
        private readonly FieldDef? _keyField;
        private readonly byte[]? _key;
        private readonly StringEncryptionSettings _settings;
        private readonly List<byte[]>? _encryptedStrings;
        private readonly Dictionary<string, int>? _stringIndexMap;
        private readonly IReadOnlyList<DecryptVariant>? _decryptVariants;
        private readonly VariantCursor? _cursor;
        private readonly int _cctorPrefixCount;
        private readonly int _cctorPrefixLocalCount;
        private readonly InlineStringPool? _inlinePool;
        private readonly HashSet<MethodDef> _skippedMethods;

        internal PendingFallback(
            ModuleDef module,
            PipelineContext context,
            TypeDef decryptorType,
            FieldDef keyField,
            byte[] key,
            StringEncryptionSettings settings,
            List<byte[]> encryptedStrings,
            Dictionary<string, int> stringIndexMap,
            IReadOnlyList<DecryptVariant> decryptVariants,
            VariantCursor cursor,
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
            _encryptedStrings = encryptedStrings;
            _stringIndexMap = stringIndexMap;
            _decryptVariants = decryptVariants;
            _cursor = cursor;
            _cctorPrefixCount = cctorPrefixCount;
            _cctorPrefixLocalCount = cctorPrefixLocalCount;
            _skippedMethods = skippedMethods;
        }

        internal PendingFallback(
            ModuleDef module,
            PipelineContext context,
            StringEncryptionSettings settings,
            InlineStringPool inlinePool,
            HashSet<MethodDef> skippedMethods)
        {
            _module = module;
            _context = context;
            _settings = settings;
            _inlinePool = inlinePool;
            _skippedMethods = skippedMethods;
        }

        public int EncryptDroppedMethods(IEnumerable<MethodDef> droppedMethods, CancellationToken cancellationToken)
        {
            var added = 0;
            if (_inlinePool is not null)
            {
                foreach (var method in droppedMethods)
                {
                    if (!_skippedMethods.Remove(method) || !method.HasBody)
                        continue;

                    added += EncryptMethodStringsInline(method, _settings, _inlinePool, cancellationToken);
                }

                return added;
            }

            foreach (var method in droppedMethods)
            {
                if (!_skippedMethods.Remove(method) || !method.HasBody)
                    continue;

                added += EncryptMethodStrings(
                    method,
                    _key!,
                    _settings,
                    _encryptedStrings!,
                    _stringIndexMap!,
                    _decryptVariants!,
                    _cursor!,
                    cancellationToken);
            }

            if (added > 0 && _decryptorType is not null)
            {
                var cctorBody = _decryptorType.FindMethod(".cctor")?.Body;
                var trailingUnmask = cctorBody is not null && _keyField is not null
                    ? DecryptorIl.ExtractTrailingUnmask(cctorBody, _cctorPrefixCount, _keyField)
                    : null;
                if (!_module.Types.Contains(_decryptorType))
                    RuntimeInjection.AddType(_context, _decryptorType);
                StoreEncryptedStrings(_module, _decryptorType, _encryptedStrings!, _cctorPrefixCount, _cctorPrefixLocalCount);
                if (trailingUnmask is { } unmask && cctorBody is not null)
                    DecryptorIl.AppendUnmaskBeforeRet(cctorBody, unmask.LoadKey, unmask.CallUnmask);
            }

            return added;
        }
    }

    private static TypeDef CreateDecryptorType(
        ModuleDef module,
        EncryptionAlgorithm algorithm,
        (int XorKey, int Offset)[] variantParams,
        bool cacheStrings,
        bool useSiteSalt,
        out FieldDef keyField,
        out FieldDef[] indexXorFields,
        out IReadOnlyList<DecryptVariant> decryptVariants)
    {
        // Create internal static class for decryption
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<StringDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

        // Add key field
        keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        var stringsField = new FieldDefUser(
            "_s",
            new FieldSig(new SZArraySig(new SZArraySig(module.CorLibTypes.Byte))),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(stringsField);

        // Optional cache field for decrypted strings; omitted completely when CacheStrings == false.
        FieldDef? cacheField = null;
        if (cacheStrings)
        {
            cacheField = new FieldDefUser(
                "_c",
                new FieldSig(new SZArraySig(module.CorLibTypes.String)),
                FieldAttributes.Private | FieldAttributes.Static);
            typeDef.Fields.Add(cacheField);
        }

        var bytesDecrypt = algorithm == EncryptionAlgorithm.Aes256
            ? DecryptorIl.CreateAesDecryptBytes(module, "AesDecrypt", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateSaltedXorDecryptBytes(module, "XorDecrypt", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);
        var utf16 = DecryptorIl.CreateUtf16ToString(module);
        typeDef.Methods.Add(utf16);

        var variants = new List<DecryptVariant>(variantParams.Length);
        indexXorFields = new FieldDef[variantParams.Length];
        for (var v = 0; v < variantParams.Length; v++)
        {
            var xorFieldName = v == 0 ? "_x" : "_x" + (v + 1);
            var indexXorField = new FieldDefUser(
                xorFieldName,
                new FieldSig(module.CorLibTypes.Int32),
                FieldAttributes.Private | FieldAttributes.Static);
            typeDef.Fields.Add(indexXorField);
            indexXorFields[v] = indexXorField;

            var (xorKey, offset) = variantParams[v];
            var methodName = v == 0 ? "Decrypt" : "Decrypt" + (v + 1);
            var decryptMethod = DecryptorIl.CreateStringDecrypt(
                module,
                keyField,
                stringsField,
                cacheField,
                indexXorField,
                bytesDecrypt,
                utf16,
                methodName,
                offset,
                cacheStrings: cacheStrings,
                useSiteSalt: useSiteSalt);
            typeDef.Methods.Add(decryptMethod);
            variants.Add(new DecryptVariant(decryptMethod, xorKey, offset));
        }

        decryptVariants = variants;
        return typeDef;
    }

    private static MethodDef InitializeDecryptorCctor(
        ModuleDef module,
        TypeDef typeDef,
        FieldDef keyField,
        byte[] embeddedKey,
        (int XorKey, int Offset)[] variantParams,
        FieldDef[] indexXorFields,
        out int cctorPrefixCount,
        out int cctorPrefixLocalCount)
    {
        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var body = new CilBody { InitLocals = true };
        cctor.Body = body;
        DecryptorIl.EmitEncodedKey(body, module, keyField, embeddedKey);

        for (var v = 0; v < variantParams.Length; v++)
        {
            body.Instructions.Add(Instruction.CreateLdcI4(variantParams[v].XorKey));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, indexXorFields[v]));
        }

        cctorPrefixCount = body.Instructions.Count;
        cctorPrefixLocalCount = body.Variables.Count;
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);
        return cctor;
    }

    private static void StoreEncryptedStrings(
        ModuleDef module,
        TypeDef decryptorType,
        List<byte[]> strings,
        int cctorPrefixCount,
        int cctorPrefixLocalCount)
    {
        var stringsField = decryptorType.FindField("_s");
        var cacheField = decryptorType.FindField("_c");
        var cctor = decryptorType.FindMethod(".cctor");

        if (cctor?.Body == null || stringsField == null)
            throw new InvalidOperationException("String decryptor storage is missing; refusing to emit a broken assembly.");

        var body = cctor.Body;
        DecryptorIl.ResetRvaStorage(decryptorType, body, cctorPrefixCount, cctorPrefixLocalCount);
        DecryptorIl.EmitByteArrayArray(body, module, stringsField, strings);
        if (cacheField != null)
        {
            body.Instructions.Add(Instruction.CreateLdcI4(strings.Count));
            body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.String.TypeDefOrRef));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, cacheField));
        }
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
    }

    internal const char ResourceCipherPrefix = '\u0001';
    internal const string ResourceCipherTag = "\u0001\u0002\u000E";

    private bool EncryptResourceStrings(
        ModuleDef module,
        TypeDef decryptorType,
        byte[] key,
        StringEncryptionSettings settings,
        ObfuscationStatistics stats,
        PipelineContext context)
    {
        var encryptedAny = false;
        for (var i = 0; i < module.Resources.Count; i++)
        {
            if (module.Resources[i] is not EmbeddedResource embedded)
                continue;

            var name = embedded.Name.String;
            if (!name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var data = embedded.CreateReader().ToArray();
            var encrypted = TryEncryptResourceFile(
                data, key, settings, out var rewritten, out var count, out var alreadyProtected, out var error);

            if (alreadyProtected > 0)
            {
                // The runtime hook strips ONE layer, so wrapping Obfy ciphertext a second time would make
                // the app read the inner ciphertext as the value. Leave those strings as they are.
                context.Warnings.Add(
                    $"StringEncryption: {alreadyProtected} string(s) in resource '{name}' already carry Obfy encryption " +
                    "(the input looks like Obfy output) and were not encrypted again.");
            }

            if (!encrypted)
            {
                if (error != null)
                {
                    // Log the exception type only: exception messages can carry content from the input.
                    _logger.LogWarning(
                        "Failed to rewrite resource strings in {Name}: {ExceptionType}", name, error.GetType().Name);
                    context.Warnings.Add(
                        $"StringEncryption: resource '{name}' could not be read or rewritten, so its strings were NOT encrypted.");
                    context.SkippedItems.Add(new SkippedItem
                    {
                        Reason = SkipReason.UnsupportedConstruct,
                        ItemType = SkippedItemType.Resource,
                        ItemName = name,
                        Details = "The resource could not be read or rewritten; its strings were left in plaintext."
                    });
                }
                else if (alreadyProtected == 0)
                {
                    // Nothing in the resource was long enough to encrypt.
                    context.SkippedItems.Add(SkippedItem.ResourceExcluded(name));
                }

                continue;
            }

            module.Resources[i] = new EmbeddedResource(embedded.Name, rewritten, embedded.Attributes);
            stats.StringsEncrypted += count;
            encryptedAny = true;
            _logger.LogDebug("Encrypted {Count} resource strings in {Name}", count, name);
        }

        if (encryptedAny)
            RewriteResourceManagerGetString(module, decryptorType, context);

        return encryptedAny;
    }

    private static bool TryEncryptResourceFile(
        byte[] data,
        byte[] key,
        StringEncryptionSettings settings,
        out byte[] rewritten,
        out int count,
        out int alreadyProtected,
        out Exception? error)
    {
        rewritten = data;
        count = 0;
        alreadyProtected = 0;
        error = null;
        try
        {
            using var input = new MemoryStream(data, writable: false);
            using var reader = new System.Resources.ResourceReader(input);
            using var output = new MemoryStream();
            using var writer = new System.Resources.ResourceWriter(output);

            var enumerator = reader.GetEnumerator();
            while (enumerator.MoveNext())
            {
                var value = enumerator.Value;
                if (value is string prefixed && prefixed.StartsWith(ResourceCipherTag, StringComparison.Ordinal))
                {
                    // Already Obfy ciphertext (a second pass over protected output): keep it as is.
                    alreadyProtected++;
                    writer.AddResource(enumerator.Key.ToString()!, value);
                }
                else if (value is string s && s.Length >= settings.MinStringLength)
                {
                    var encryptedBytes = EncryptStringBytes(s, key, settings.Algorithm);
                    writer.AddResource(
                        enumerator.Key.ToString()!,
                        ResourceCipherTag + Convert.ToBase64String(encryptedBytes));
                    count++;
                }
                else
                {
                    writer.AddResource(enumerator.Key.ToString()!, value);
                }
            }

            writer.Generate();
            rewritten = output.ToArray();
            return count > 0;
        }
        catch (Exception ex) when (ex is ArgumentException
            or InvalidOperationException
            or NotSupportedException
            or IOException
            or BadImageFormatException
            or System.Resources.MissingManifestResourceException)
        {
            error = ex;
            return false;
        }
    }

    private static void RewriteResourceManagerGetString(ModuleDef module, TypeDef decryptorType, PipelineContext context)
    {
        var bytesDecrypt = decryptorType.FindMethod("AesDecrypt") ?? decryptorType.FindMethod("XorDecrypt");
        var keyField = decryptorType.FindField("_k");
        if (bytesDecrypt == null || keyField == null)
            return;

        var utf16 = decryptorType.FindMethod("Utf16") ?? DecryptorIl.CreateUtf16ToString(module);
        if (!decryptorType.Methods.Contains(utf16))
            decryptorType.Methods.Add(utf16);
        var decode = CreateResourceStringDecode(module, bytesDecrypt, keyField, utf16);
        decryptorType.Methods.Add(decode);
        var hook = CreateResourceStringHook(module, decode, paramCount: 1);
        var hook2 = CreateResourceStringHook(module, decode, paramCount: 2);
        decryptorType.Methods.Add(hook);
        decryptorType.Methods.Add(hook2);

        foreach (var type in module.GetTypes())
        {
            if (RuntimeInjection.IsInjectedHelper(context, type))
                continue;

            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                var instructions = method.Body.Instructions;
                var modified = false;
                for (var i = 0; i < instructions.Count; i++)
                {
                    var instr = instructions[i];
                    if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt)
                        continue;
                    if (instr.Operand is not IMethod called)
                        continue;
                    if (called.Name != "GetString")
                        continue;
                    if (called.DeclaringType?.FullName != "System.Resources.ResourceManager")
                        continue;
                    var sig = called.MethodSig;
                    if (sig is not { HasThis: true })
                        continue;
                    if (sig.RetType?.RemovePinnedAndModifiers().ElementType != ElementType.String)
                        continue;

                    var paramCount = sig.Params.Count;
                    if (paramCount == 1)
                    {
                        if (sig.Params[0].RemovePinnedAndModifiers().ElementType != ElementType.String)
                            continue;
                    }
                    else if (paramCount == 2)
                    {
                        if (sig.Params[0].RemovePinnedAndModifiers().ElementType != ElementType.String ||
                            sig.Params[1].RemovePinnedAndModifiers().FullName != "System.Globalization.CultureInfo")
                            continue;
                    }
                    else
                    {
                        continue;
                    }

                    if (i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1]))
                    {
                        var isValidTail = instructions[i - 1].OpCode == OpCodes.Tailcall &&
                            !(i > 1 && ObfuscatorHelpers.IsPrefix(instructions[i - 2])) &&
                            i + 1 < instructions.Count &&
                            instructions[i + 1].OpCode == OpCodes.Ret;
                        if (!isValidTail)
                            continue;
                    }

                    instr.OpCode = OpCodes.Call;
                    instr.Operand = paramCount == 1 ? hook : hook2;
                    modified = true;
                }

                if (modified)
                    method.Body.UpdateInstructionOffsets();
            }
        }
    }

    private static MethodDef CreateResourceStringHook(ModuleDef module, MethodDef decode, int paramCount)
    {
        var rmType = FrameworkReferences.Type(module, "System.Resources", "ResourceManager");
        var cultureType = FrameworkReferences.Type(module, "System.Globalization", "CultureInfo");

        MethodSig sig = paramCount == 1
            ? MethodSig.CreateStatic(module.CorLibTypes.String, new ClassSig(rmType), module.CorLibTypes.String)
            : MethodSig.CreateStatic(module.CorLibTypes.String, new ClassSig(rmType), module.CorLibTypes.String, new ClassSig(cultureType));

        var method = new MethodDefUser(
            paramCount == 1 ? "Ds" : "Ds2",
            sig,
            MethodAttributes.Assembly | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        MemberRef getString = paramCount == 1
            ? new MemberRefUser(module, "GetString",
                MethodSig.CreateInstance(module.CorLibTypes.String, module.CorLibTypes.String), rmType)
            : new MemberRefUser(module, "GetString",
                MethodSig.CreateInstance(module.CorLibTypes.String, module.CorLibTypes.String, new ClassSig(cultureType)), rmType);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        if (paramCount == 2)
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getString));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, decode));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateResourceStringDecode(
        ModuleDef module, MethodDef bytesDecrypt, FieldDef keyField, MethodDef utf16ToString)
    {
        var convertType = FrameworkReferences.Type(module, "System", "Convert");
        var stringType = FrameworkReferences.Type(module, "System", "String");

        var method = new MethodDefUser(
            "Dr",
            MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.String),
            MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var sLocal = new Local(module.CorLibTypes.String);
        var resultLocal = new Local(module.CorLibTypes.String);
        body.Variables.Add(sLocal);
        body.Variables.Add(resultLocal);

        var fromBase64 = new MemberRefUser(module, "FromBase64String",
            MethodSig.CreateStatic(new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.String), convertType);
        var getLength = new MemberRefUser(module, "get_Length",
            MethodSig.CreateInstance(module.CorLibTypes.Int32), stringType);
        var getChars = new MemberRefUser(module, "get_Chars",
            MethodSig.CreateInstance(module.CorLibTypes.Char, module.CorLibTypes.Int32), stringType);
        var substring = new MemberRefUser(module, "Substring",
            MethodSig.CreateInstance(module.CorLibTypes.String, module.CorLibTypes.Int32), stringType);

        var retPlain = Instruction.Create(OpCodes.Ldloc, sLocal);
        var catchPop = Instruction.Create(OpCodes.Pop);
        var tryStart = Instruction.Create(OpCodes.Ldloc, sLocal);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, retPlain));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getLength));
        body.Instructions.Add(Instruction.CreateLdcI4(ResourceCipherTag.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, retPlain));
        for (var idx = 0; idx < ResourceCipherTag.Length; idx++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
            body.Instructions.Add(Instruction.CreateLdcI4(idx));
            body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getChars));
            body.Instructions.Add(Instruction.CreateLdcI4(ResourceCipherTag[idx]));
            body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retPlain));
        }

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.CreateLdcI4(ResourceCipherTag.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, substring));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, fromBase64));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, utf16ToString));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
        var afterTry = Instruction.Create(OpCodes.Ldloc, resultLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

        body.Instructions.Add(catchPop);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retPlain));
        body.Instructions.Add(retPlain);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.Instructions.Add(afterTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchPop,
            HandlerStart = catchPop,
            HandlerEnd = retPlain,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });

        body.UpdateInstructionOffsets();
        return method;
    }
}
