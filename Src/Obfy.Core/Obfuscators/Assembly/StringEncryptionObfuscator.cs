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
            var protectedXamlStrings = context.Settings.SymbolRenaming.Enabled && context.Settings.SymbolRenaming.RewriteXaml
                ? XamlIlStringSync.CollectProtectedStringInstructions(module)
                : null;

            if (settings.UnmanagedStrings && context.Settings.RuntimeProfile == RuntimeProfile.Default)
            {
                return Task.FromResult(ObfuscateUnmanagedStrings(
                    module, context, settings, stats, skipVirtualized, skippedForVm, protectedXamlStrings, cancellationToken));
            }

            if (settings.InlineStrings)
            {
                return Task.FromResult(ObfuscateInlineStrings(
                    module, context, settings, stats, skipVirtualized, skippedForVm, protectedXamlStrings, cancellationToken));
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
                            protectedXamlStrings,
                            cancellationToken);
                    }
                }
            }

            var encryptedResources = settings.EncryptResourceStrings
                && EncryptResourceStrings(module, decryptorType, key, settings, stats, context);

            var cctorPrefixCount = 0;
            var cctorPrefixLocalCount = 0;
            var boundAtOrigin = false;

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
                boundAtOrigin = true;
            }
            else if (skippedForVm is { Count: > 0 } && settings.EncryptConstantStrings)
            {
                // Defer AntiTamper bridge masking until P24 when PendingFallback emits the decryptor.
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
                    variantParams,
                    indexXorFields,
                    cctorPrefixCount,
                    cctorPrefixLocalCount,
                    boundAtOrigin,
                    skippedForVm,
                    protectedXamlStrings);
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
        HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings,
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
                        protectedXamlStrings,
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
                skippedForVm,
                protectedXamlStrings);
        }

        _logger.LogInformation("Encrypted {Count} strings (inline mode)", stats.StringsEncrypted);
        return ObfuscationResult.Successful(stats);
    }

    private ObfuscationResult ObfuscateUnmanagedStrings(
        ModuleDef module,
        PipelineContext context,
        StringEncryptionSettings settings,
        ObfuscationStatistics stats,
        IReadOnlySet<MethodDef>? skipVirtualized,
        HashSet<MethodDef>? skippedForVm,
        HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings,
        CancellationToken cancellationToken)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var streamSeed = GenerateNonZeroInt32();
        var offsetXor = GenerateNonZeroInt32();
        int lenXor;
        do
        {
            lenXor = GenerateNonZeroInt32();
        }
        while (lenXor == offsetXor);

        var unmanagedPool = new UnmanagedStringPool(module, key, streamSeed, offsetXor, lenXor);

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
                    stats.StringsEncrypted += EncryptMethodStringsUnmanaged(
                        method,
                        settings,
                        unmanagedPool,
                        protectedXamlStrings,
                        cancellationToken);
                }
            }
        }

        if (settings.EncryptResourceStrings && HasEncryptableResourceFiles(module))
        {
            var resKey = EncryptionHelper.GenerateKey(settings.Algorithm);
            var resDecryptorType = CreateResourceOnlyDecryptorType(module, settings.Algorithm, out var resKeyField);
            if (EncryptResourceStrings(module, resDecryptorType, resKey, settings, stats, context))
            {
                var bridgeSecret = context.IntegrityBridgeSecret;
                var embeddedResKey = DecryptorIl.MaskKey(resKey, bridgeSecret);
                var resCctor = new MethodDefUser(
                    ".cctor",
                    MethodSig.CreateStatic(module.CorLibTypes.Void),
                    MethodAttributes.Private | MethodAttributes.Static |
                    MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
                resCctor.Body = new CilBody { InitLocals = true };
                DecryptorIl.EmitEncodedKey(resCctor.Body, module, resKeyField, embeddedResKey);
                resCctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                resCctor.Body.UpdateInstructionOffsets();
                resDecryptorType.Methods.Add(resCctor);
                if (bridgeSecret is { Length: 32 })
                    context.IntegrityBoundKeyFields.Add((resCctor, resKeyField));
                RuntimeInjection.AddType(context, resDecryptorType);
            }
        }

        var unmanagedBoundAtOrigin = false;
        if (unmanagedPool.HasEntries)
        {
            var bridgeSecret = context.IntegrityBridgeSecret;
            var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
            var cctor = unmanagedPool.InitializeCctor(embeddedKey);
            if (bridgeSecret is { Length: 32 })
                context.IntegrityBoundKeyFields.Add((cctor, unmanagedPool.KeyField));

            unmanagedPool.FinalizeBlobAndRegister(context);
            unmanagedBoundAtOrigin = true;
        }
        else if (skippedForVm is { Count: > 0 } && settings.EncryptConstantStrings)
        {
            // Defer AntiTamper bridge masking until P24 when PendingFallback emits the decryptor.
            unmanagedPool.InitializeCctor(key);
        }

        if (skippedForVm is { Count: > 0 } && settings.EncryptConstantStrings)
        {
            context.StringEncryptionFallback = new PendingFallback(
                module,
                context,
                settings,
                unmanagedPool,
                key,
                unmanagedBoundAtOrigin,
                skippedForVm,
                protectedXamlStrings);
        }

        _logger.LogInformation("Encrypted {Count} strings (unmanaged RVA mode)", stats.StringsEncrypted);
        return ObfuscationResult.Successful(stats);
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
        HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings,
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

            if (protectedXamlStrings is not null && protectedXamlStrings.Contains((method, instructions[i])))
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

    private static int EncryptMethodStringsUnmanaged(
        MethodDef method,
        StringEncryptionSettings settings,
        UnmanagedStringPool pool,
        HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings,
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

            if (protectedXamlStrings is not null && protectedXamlStrings.Contains((method, instructions[i])))
                continue;

            var originalString = instructions[i].Operand as string;
            if (string.IsNullOrEmpty(originalString) || originalString.Length < settings.MinStringLength)
                continue;

            var (targetMethod, encodedOffset, encodedLen, siteSalt) = pool.EncodeCallSite(originalString);
            var originalInstr = instructions[i];
            ObfuscatorHelpers.SetLdcI4(originalInstr, encodedOffset);
            instructions.Insert(i + 1, Instruction.CreateLdcI4(encodedLen));
            instructions.Insert(i + 2, Instruction.CreateLdcI4(siteSalt));
            instructions.Insert(i + 3, Instruction.Create(OpCodes.Call, targetMethod));
            i += 3;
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

    internal sealed class UnmanagedStringPool
    {
        private const int StackAllocCharLimit = 4096;

        private readonly ModuleDef _module;
        private readonly byte[] _key;
        private readonly int _streamSeed;
        private readonly int _offsetXor;
        private readonly int _lenXor;
        private readonly List<byte> _blob = new();
        private readonly Dictionary<string, (int Offset, int Length, bool IsAscii)> _entries = new(StringComparer.Ordinal);
        private readonly TypeDef _blobType;
        private readonly FieldDef _rvaField;
        private readonly FieldDef _offsetXorField;
        private readonly FieldDef _lenXorField;
        private readonly MethodDef _ksMethod;
        private readonly MethodDef _decodeAsciiMethod;
        private readonly MethodDef _decodeUtf16Method;

        public TypeDef Type { get; }
        public FieldDef KeyField { get; }
        public bool HasEntries => _blob.Count > 0;

        public UnmanagedStringPool(
            ModuleDef module,
            byte[] key,
            int streamSeed,
            int offsetXor,
            int lenXor)
        {
            _module = module;
            _key = key;
            _streamSeed = streamSeed;
            _offsetXor = offsetXor;
            _lenXor = lenXor;

            Type = new TypeDefUser(
                "Obfy.Runtime",
                "<UnmanagedStr>",
                module.CorLibTypes.Object.TypeDefOrRef)
            {
                Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
            };

            KeyField = new FieldDefUser(
                "_k",
                new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
                FieldAttributes.Private | FieldAttributes.Static);
            Type.Fields.Add(KeyField);

            _offsetXorField = new FieldDefUser(
                "_ox",
                new FieldSig(module.CorLibTypes.Int32),
                FieldAttributes.Private | FieldAttributes.Static);
            Type.Fields.Add(_offsetXorField);

            _lenXorField = new FieldDefUser(
                "_lx",
                new FieldSig(module.CorLibTypes.Int32),
                FieldAttributes.Private | FieldAttributes.Static);
            Type.Fields.Add(_lenXorField);

            _blobType = new TypeDefUser(
                "Obfy.Runtime",
                "<UnmanagedBlob>",
                FrameworkReferences.Type(module, "System", "ValueType"))
            {
                Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                             TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                ClassLayout = new ClassLayoutUser(1, 1)
            };
            Type.NestedTypes.Add(_blobType);

            _rvaField = new FieldDefUser(
                "_rva",
                new FieldSig(new ValueTypeSig(_blobType)),
                FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
            {
                InitialValue = [0]
            };
            Type.Fields.Add(_rvaField);

            _ksMethod = CreateKeyStreamMethod();
            Type.Methods.Add(_ksMethod);

            _decodeAsciiMethod = CreateDecodeAsciiMethod();
            Type.Methods.Add(_decodeAsciiMethod);

            _decodeUtf16Method = CreateDecodeUtf16Method();
            Type.Methods.Add(_decodeUtf16Method);
        }

        public (MethodDef Method, int EncodedOffset, int EncodedLen, int SiteSalt) EncodeCallSite(string value)
        {
            if (!_entries.TryGetValue(value, out var entry))
            {
                var isAscii = IsPureNonZeroAscii(value);
                var rawOffset = _blob.Count;

                if (isAscii)
                {
                    var len = value.Length;
                    for (var j = 0; j < len; j++)
                        _blob.Add((byte)((byte)value[j] ^ ComputeKeyStreamByte(_key, _streamSeed, rawOffset, j)));
                    // XOR-masked NUL terminator stored directly in the RVA blob.
                    _blob.Add(ComputeKeyStreamByte(_key, _streamSeed, rawOffset, len));
                    entry = (rawOffset, len, true);
                }
                else
                {
                    var charLen = value.Length;
                    for (var j = 0; j < charLen; j++)
                    {
                        var c = value[j];
                        var byteIndex = j * 2;
                        _blob.Add((byte)((c & 0xFF) ^ ComputeKeyStreamByte(_key, _streamSeed, rawOffset, byteIndex)));
                        _blob.Add((byte)((c >> 8) ^ ComputeKeyStreamByte(_key, _streamSeed, rawOffset, byteIndex + 1)));
                    }
                    entry = (rawOffset, charLen, false);
                }

                _entries[value] = entry;
            }

            int siteSalt;
            int encodedOffset;
            int encodedLen;
            do
            {
                siteSalt = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
                encodedOffset = unchecked(entry.Offset ^ _offsetXor ^ siteSalt);
                encodedLen = unchecked(entry.Length ^ _lenXor ^ siteSalt);
            }
            while (siteSalt == 0 || encodedOffset == entry.Offset || encodedLen == entry.Length);

            return (entry.IsAscii ? _decodeAsciiMethod : _decodeUtf16Method, encodedOffset, encodedLen, siteSalt);
        }

        public MethodDef InitializeCctor(byte[] embeddedKey)
        {
            var cctor = new MethodDefUser(
                ".cctor",
                MethodSig.CreateStatic(_module.CorLibTypes.Void),
                MethodAttributes.Private | MethodAttributes.Static |
                MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
            var body = new CilBody { InitLocals = true };
            cctor.Body = body;

            DecryptorIl.EmitEncodedKey(body, _module, KeyField, embeddedKey);
            body.Instructions.Add(Instruction.CreateLdcI4(_offsetXor));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, _offsetXorField));
            body.Instructions.Add(Instruction.CreateLdcI4(_lenXor));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, _lenXorField));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            body.UpdateInstructionOffsets();
            Type.Methods.Add(cctor);
            return cctor;
        }

        public void FinalizeBlobAndRegister(PipelineContext context)
        {
            var rawBlob = _blob.Count > 0 ? _blob.ToArray() : [0];
            _rvaField.InitialValue = rawBlob;
            _blobType.ClassLayout = new ClassLayoutUser(1, (uint)rawBlob.Length);
            if (!_module.Types.Contains(Type))
                RuntimeInjection.AddType(context, Type, RuntimeHelperOptions.Default);
        }

        internal static bool IsPureNonZeroAscii(string value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c < 1 || c > 0x7F)
                    return false;
            }
            return true;
        }

        internal static byte ComputeKeyStreamByte(ReadOnlySpan<byte> key, int streamSeed, int offset, int i)
        {
            unchecked
            {
                var keyLen = (uint)key.Length;
                var k0 = key[(int)((uint)(i + offset) % keyLen)];
                var k1 = key[(int)((uint)(i * 7 + offset * 13 + 5) % keyLen)];
                var s = (uint)streamSeed
                    ^ ((uint)offset * 0x9E3779B9u)
                    ^ ((uint)i * 0x85EBCA6Bu);
                s += (uint)(k0 ^ (k1 << 8));
                s ^= s >> 15;
                s *= 0x85EBCA6Bu;
                s ^= s >> 13;
                s *= 0xC2B2AE35u;
                s ^= s >> 16;
                return (byte)(s ^ (s >> 8));
            }
        }

        private MethodDef CreateKeyStreamMethod()
        {
            var method = new MethodDefUser(
                "Ks",
                MethodSig.CreateStatic(
                    _module.CorLibTypes.Byte,
                    new SZArraySig(_module.CorLibTypes.Byte),
                    _module.CorLibTypes.Int32,
                    _module.CorLibTypes.Int32),
                MethodAttributes.Private | MethodAttributes.Static);
            var body = new CilBody { InitLocals = true };
            method.Body = body;

            var k0Local = new Local(_module.CorLibTypes.Int32);
            var k1Local = new Local(_module.CorLibTypes.Int32);
            var sLocal = new Local(_module.CorLibTypes.Int32);
            body.Variables.Add(k0Local);
            body.Variables.Add(k1Local);
            body.Variables.Add(sLocal);

            var ins = body.Instructions;

            // k0 = key[(uint)(i + offset) % (uint)key.Length]
            ins.Add(Instruction.Create(OpCodes.Ldarg_0));
            ins.Add(Instruction.Create(OpCodes.Ldarg_2));
            ins.Add(Instruction.Create(OpCodes.Ldarg_1));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldarg_0));
            ins.Add(Instruction.Create(OpCodes.Ldlen));
            ins.Add(Instruction.Create(OpCodes.Conv_I4));
            ins.Add(Instruction.Create(OpCodes.Rem_Un));
            ins.Add(Instruction.Create(OpCodes.Ldelem_U1));
            ins.Add(Instruction.Create(OpCodes.Stloc, k0Local));

            // k1 = key[(uint)(i * 7 + offset * 13 + 5) % (uint)key.Length]
            ins.Add(Instruction.Create(OpCodes.Ldarg_0));
            ins.Add(Instruction.Create(OpCodes.Ldarg_2));
            ins.Add(Instruction.CreateLdcI4(7));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Ldarg_1));
            ins.Add(Instruction.CreateLdcI4(13));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.CreateLdcI4(5));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldarg_0));
            ins.Add(Instruction.Create(OpCodes.Ldlen));
            ins.Add(Instruction.Create(OpCodes.Conv_I4));
            ins.Add(Instruction.Create(OpCodes.Rem_Un));
            ins.Add(Instruction.Create(OpCodes.Ldelem_U1));
            ins.Add(Instruction.Create(OpCodes.Stloc, k1Local));

            // s = (streamSeed ^ (offset * 0x9E3779B9) ^ (i * 0x85EBCA6B)) + (k0 ^ (k1 << 8))
            ins.Add(Instruction.CreateLdcI4(_streamSeed));
            ins.Add(Instruction.Create(OpCodes.Ldarg_1));
            ins.Add(Instruction.CreateLdcI4(unchecked((int)0x9E3779B9u)));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Ldarg_2));
            ins.Add(Instruction.CreateLdcI4(unchecked((int)0x85EBCA6Bu)));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Ldloc, k0Local));
            ins.Add(Instruction.Create(OpCodes.Ldloc, k1Local));
            ins.Add(Instruction.CreateLdcI4(8));
            ins.Add(Instruction.Create(OpCodes.Shl));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Stloc, sLocal));

            EmitXorShiftRight(ins, sLocal, 15);
            EmitMulConst(ins, sLocal, unchecked((int)0x85EBCA6Bu));
            EmitXorShiftRight(ins, sLocal, 13);
            EmitMulConst(ins, sLocal, unchecked((int)0xC2B2AE35u));
            EmitXorShiftRight(ins, sLocal, 16);

            ins.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
            ins.Add(Instruction.CreateLdcI4(8));
            ins.Add(Instruction.Create(OpCodes.Shr_Un));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Conv_U1));
            ins.Add(Instruction.Create(OpCodes.Ret));

            body.UpdateInstructionOffsets();
            return method;
        }

        private MethodDef CreateDecodeAsciiMethod()
        {
            var method = new MethodDefUser(
                "DecodeAscii",
                MethodSig.CreateStatic(
                    _module.CorLibTypes.String,
                    _module.CorLibTypes.Int32,
                    _module.CorLibTypes.Int32,
                    _module.CorLibTypes.Int32),
                MethodImplAttributes.IL | MethodImplAttributes.Managed | MethodImplAttributes.NoInlining,
                MethodAttributes.Assembly | MethodAttributes.Static);
            var body = new CilBody { InitLocals = true };
            method.Body = body;

            var offsetLocal = new Local(_module.CorLibTypes.Int32);
            var lenLocal = new Local(_module.CorLibTypes.Int32);
            var keyLocal = new Local(new SZArraySig(_module.CorLibTypes.Byte));
            var blobLocal = new Local(new PtrSig(_module.CorLibTypes.Byte));
            var totalBytesLocal = new Local(_module.CorLibTypes.Int32);
            var bufLocal = new Local(new PtrSig(_module.CorLibTypes.Byte));
            var iLocal = new Local(_module.CorLibTypes.Int32);
            var resultLocal = new Local(_module.CorLibTypes.String);
            var charsLocal = new Local(new SZArraySig(_module.CorLibTypes.Char));
            foreach (var l in new[] { offsetLocal, lenLocal, keyLocal, blobLocal, totalBytesLocal, bufLocal, iLocal, resultLocal, charsLocal })
                body.Variables.Add(l);

            var ins = body.Instructions;
            var sbytePtrCtor = new MemberRefUser(
                _module,
                ".ctor",
                MethodSig.CreateInstance(_module.CorLibTypes.Void, new PtrSig(_module.CorLibTypes.SByte)),
                _module.CorLibTypes.String.TypeDefOrRef);
            var charArrCtor = new MemberRefUser(
                _module,
                ".ctor",
                MethodSig.CreateInstance(_module.CorLibTypes.Void, new SZArraySig(_module.CorLibTypes.Char)),
                _module.CorLibTypes.String.TypeDefOrRef);

            var lenPositive = Instruction.Create(OpCodes.Ldsfld, KeyField);
            var largeFallback = Instruction.Create(OpCodes.Ldloc, lenLocal);
            EmitDecodePrefix(ins, offsetLocal, lenLocal, keyLocal, blobLocal, lenPositive, largeFallback, charArrCtor);

            // Stack path (len <= 4096): totalBytes = len + 1; buf = localloc(totalBytes);
            ins.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Stloc, totalBytesLocal));

            ins.Add(Instruction.Create(OpCodes.Ldloc, totalBytesLocal));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Localloc));
            ins.Add(Instruction.Create(OpCodes.Stloc, bufLocal));

            // Decode len + 1 bytes (text + NUL terminator) from _rva onto stack buffer.
            var decodeLoopHead = Instruction.Create(OpCodes.Ldloc, bufLocal);
            var decodeLoopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Br, decodeLoopCheck));

            ins.Add(decodeLoopHead);
            ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Add));
            EmitReadDecryptedByte(ins, blobLocal, offsetLocal, keyLocal, iLocal);
            ins.Add(Instruction.Create(OpCodes.Conv_U1));
            ins.Add(Instruction.Create(OpCodes.Stind_I1));

            EmitIncrement(ins, iLocal);
            ins.Add(decodeLoopCheck);
            ins.Add(Instruction.Create(OpCodes.Ldloc, totalBytesLocal));
            ins.Add(Instruction.Create(OpCodes.Blt, decodeLoopHead));

            // Guard NUL termination if key was tampered/corrupted (e.g. stealth bridge corruption).
            ins.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stind_I1));

            // Materialize via new string((sbyte*)buf)
            ins.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
            ins.Add(Instruction.Create(OpCodes.Newobj, sbytePtrCtor));
            ins.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

            EmitZeroStackBuffer(ins, bufLocal, totalBytesLocal, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
            ins.Add(Instruction.Create(OpCodes.Ret));

            // Heap fallback (> 4096 chars): decode into char[len], materialize, clear char[]
            ins.Add(largeFallback);
            ins.Add(Instruction.Create(OpCodes.Newarr, _module.CorLibTypes.Char.TypeDefOrRef));
            ins.Add(Instruction.Create(OpCodes.Stloc, charsLocal));

            var largeDecodeHead = Instruction.Create(OpCodes.Ldloc, charsLocal);
            var largeDecodeCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Br, largeDecodeCheck));

            ins.Add(largeDecodeHead);
            ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            EmitReadDecryptedByte(ins, blobLocal, offsetLocal, keyLocal, iLocal);
            ins.Add(Instruction.Create(OpCodes.Conv_U1));
            ins.Add(Instruction.Create(OpCodes.Stelem_I2));

            EmitIncrement(ins, iLocal);
            ins.Add(largeDecodeCheck);
            ins.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
            ins.Add(Instruction.Create(OpCodes.Blt, largeDecodeHead));

            ins.Add(Instruction.Create(OpCodes.Ldloc, charsLocal));
            ins.Add(Instruction.Create(OpCodes.Newobj, charArrCtor));
            ins.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

            EmitZeroCharArray(ins, charsLocal, lenLocal, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
            ins.Add(Instruction.Create(OpCodes.Ret));

            body.UpdateInstructionOffsets();
            return method;
        }

        private MethodDef CreateDecodeUtf16Method()
        {
            var method = new MethodDefUser(
                "DecodeUtf16",
                MethodSig.CreateStatic(
                    _module.CorLibTypes.String,
                    _module.CorLibTypes.Int32,
                    _module.CorLibTypes.Int32,
                    _module.CorLibTypes.Int32),
                MethodImplAttributes.IL | MethodImplAttributes.Managed | MethodImplAttributes.NoInlining,
                MethodAttributes.Assembly | MethodAttributes.Static);
            var body = new CilBody { InitLocals = true };
            method.Body = body;

            var offsetLocal = new Local(_module.CorLibTypes.Int32);
            var charLenLocal = new Local(_module.CorLibTypes.Int32);
            var keyLocal = new Local(new SZArraySig(_module.CorLibTypes.Byte));
            var blobLocal = new Local(new PtrSig(_module.CorLibTypes.Byte));
            var byteLenLocal = new Local(_module.CorLibTypes.Int32);
            var bufLocal = new Local(new PtrSig(_module.CorLibTypes.Byte));
            var iLocal = new Local(_module.CorLibTypes.Int32);
            var byteOffLocal = new Local(_module.CorLibTypes.Int32);
            var loLocal = new Local(_module.CorLibTypes.Int32);
            var hiLocal = new Local(_module.CorLibTypes.Int32);
            var resultLocal = new Local(_module.CorLibTypes.String);
            var charsLocal = new Local(new SZArraySig(_module.CorLibTypes.Char));
            foreach (var l in new[]
                     {
                         offsetLocal, charLenLocal, keyLocal, blobLocal, byteLenLocal,
                         bufLocal, iLocal, byteOffLocal, loLocal, hiLocal, resultLocal, charsLocal
                     })
            {
                body.Variables.Add(l);
            }

            var ins = body.Instructions;
            var charPtrLenCtor = new MemberRefUser(
                _module,
                ".ctor",
                MethodSig.CreateInstance(
                    _module.CorLibTypes.Void,
                    new PtrSig(_module.CorLibTypes.Char),
                    _module.CorLibTypes.Int32,
                    _module.CorLibTypes.Int32),
                _module.CorLibTypes.String.TypeDefOrRef);
            var charArrCtor = new MemberRefUser(
                _module,
                ".ctor",
                MethodSig.CreateInstance(_module.CorLibTypes.Void, new SZArraySig(_module.CorLibTypes.Char)),
                _module.CorLibTypes.String.TypeDefOrRef);

            var lenPositive = Instruction.Create(OpCodes.Ldsfld, KeyField);
            var largeFallback = Instruction.Create(OpCodes.Ldloc, charLenLocal);
            EmitDecodePrefix(ins, offsetLocal, charLenLocal, keyLocal, blobLocal, lenPositive, largeFallback, charArrCtor);

            // Stack path (charLen <= 4096): byteLen = charLen * 2; buf = localloc(byteLen);
            ins.Add(Instruction.Create(OpCodes.Ldloc, charLenLocal));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_2));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Stloc, byteLenLocal));

            ins.Add(Instruction.Create(OpCodes.Ldloc, byteLenLocal));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Localloc));
            ins.Add(Instruction.Create(OpCodes.Stloc, bufLocal));

            var decodeLoopHead = Instruction.Create(OpCodes.Ldloc, iLocal);
            var decodeLoopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Br, decodeLoopCheck));

            ins.Add(decodeLoopHead);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_2));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Stloc, byteOffLocal));
            EmitDecodeUtf16CharParts(ins, blobLocal, offsetLocal, keyLocal, byteOffLocal, loLocal, hiLocal);

            ins.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, byteOffLocal));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldloc, loLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, hiLocal));
            ins.Add(Instruction.CreateLdcI4(8));
            ins.Add(Instruction.Create(OpCodes.Shl));
            ins.Add(Instruction.Create(OpCodes.Or));
            ins.Add(Instruction.Create(OpCodes.Conv_U2));
            ins.Add(Instruction.Create(OpCodes.Stind_I2));

            EmitIncrement(ins, iLocal);
            ins.Add(decodeLoopCheck);
            ins.Add(Instruction.Create(OpCodes.Ldloc, charLenLocal));
            ins.Add(Instruction.Create(OpCodes.Blt, decodeLoopHead));

            // Materialize via new string((char*)buf, 0, charLen)
            ins.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Ldloc, charLenLocal));
            ins.Add(Instruction.Create(OpCodes.Newobj, charPtrLenCtor));
            ins.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

            EmitZeroStackBuffer(ins, bufLocal, byteLenLocal, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
            ins.Add(Instruction.Create(OpCodes.Ret));

            // Heap fallback (> 4096 chars): decode into char[charLen], materialize, clear char[]
            ins.Add(largeFallback);
            ins.Add(Instruction.Create(OpCodes.Newarr, _module.CorLibTypes.Char.TypeDefOrRef));
            ins.Add(Instruction.Create(OpCodes.Stloc, charsLocal));

            var largeDecodeHead = Instruction.Create(OpCodes.Ldloc, iLocal);
            var largeDecodeCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Br, largeDecodeCheck));

            ins.Add(largeDecodeHead);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_2));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Stloc, byteOffLocal));
            EmitDecodeUtf16CharParts(ins, blobLocal, offsetLocal, keyLocal, byteOffLocal, loLocal, hiLocal);

            ins.Add(Instruction.Create(OpCodes.Ldloc, charsLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, loLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, hiLocal));
            ins.Add(Instruction.CreateLdcI4(8));
            ins.Add(Instruction.Create(OpCodes.Shl));
            ins.Add(Instruction.Create(OpCodes.Or));
            ins.Add(Instruction.Create(OpCodes.Conv_U2));
            ins.Add(Instruction.Create(OpCodes.Stelem_I2));

            EmitIncrement(ins, iLocal);
            ins.Add(largeDecodeCheck);
            ins.Add(Instruction.Create(OpCodes.Ldloc, charLenLocal));
            ins.Add(Instruction.Create(OpCodes.Blt, largeDecodeHead));

            ins.Add(Instruction.Create(OpCodes.Ldloc, charsLocal));
            ins.Add(Instruction.Create(OpCodes.Newobj, charArrCtor));
            ins.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

            EmitZeroCharArray(ins, charsLocal, charLenLocal, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
            ins.Add(Instruction.Create(OpCodes.Ret));

            body.UpdateInstructionOffsets();
            return method;
        }

        private void EmitDecodePrefix(
            IList<Instruction> ins,
            Local offsetLocal,
            Local lenLocal,
            Local keyLocal,
            Local blobLocal,
            Instruction lenPositiveAnchor,
            Instruction largeFallbackAnchor,
            MemberRefUser charArrCtor)
        {
            // offset = encodedOffset ^ _ox ^ siteSalt
            ins.Add(Instruction.Create(OpCodes.Ldarg_0));
            ins.Add(Instruction.Create(OpCodes.Ldsfld, _offsetXorField));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Ldarg_2));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));

            // len = encodedLen ^ _lx ^ siteSalt
            ins.Add(Instruction.Create(OpCodes.Ldarg_1));
            ins.Add(Instruction.Create(OpCodes.Ldsfld, _lenXorField));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Ldarg_2));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Stloc, lenLocal));

            ins.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Bgt, lenPositiveAnchor));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Newarr, _module.CorLibTypes.Char.TypeDefOrRef));
            ins.Add(Instruction.Create(OpCodes.Newobj, charArrCtor));
            ins.Add(Instruction.Create(OpCodes.Ret));

            // key = _k; blob = (byte*)&_rva;
            ins.Add(lenPositiveAnchor);
            ins.Add(Instruction.Create(OpCodes.Stloc, keyLocal));
            ins.Add(Instruction.Create(OpCodes.Ldsflda, _rvaField));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Stloc, blobLocal));

            ins.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
            ins.Add(Instruction.CreateLdcI4(StackAllocCharLimit));
            ins.Add(Instruction.Create(OpCodes.Bgt, largeFallbackAnchor));
        }

        private void EmitReadDecryptedByte(
            IList<Instruction> ins,
            Local blobLocal,
            Local offsetLocal,
            Local keyLocal,
            Local relativeByteIndexLocal)
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, blobLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, relativeByteIndexLocal));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldind_U1));

            ins.Add(Instruction.Create(OpCodes.Ldloc, keyLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, relativeByteIndexLocal));
            ins.Add(Instruction.Create(OpCodes.Call, _ksMethod));
            ins.Add(Instruction.Create(OpCodes.Xor));
        }

        private void EmitDecodeUtf16CharParts(
            IList<Instruction> ins,
            Local blobLocal,
            Local offsetLocal,
            Local keyLocal,
            Local byteOffLocal,
            Local loLocal,
            Local hiLocal)
        {
            EmitReadDecryptedByte(ins, blobLocal, offsetLocal, keyLocal, byteOffLocal);
            ins.Add(Instruction.Create(OpCodes.Stloc, loLocal));

            ins.Add(Instruction.Create(OpCodes.Ldloc, blobLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, byteOffLocal));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldind_U1));

            ins.Add(Instruction.Create(OpCodes.Ldloc, keyLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, byteOffLocal));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Call, _ksMethod));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Stloc, hiLocal));
        }

        private static void EmitZeroStackBuffer(IList<Instruction> ins, Local bufLocal, Local byteCountLocal, Local iLocal)
        {
            var head = Instruction.Create(OpCodes.Ldloc, bufLocal);
            var check = Instruction.Create(OpCodes.Ldloc, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Br, check));

            ins.Add(head);
            ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Volatile));
            ins.Add(Instruction.Create(OpCodes.Stind_I1));

            EmitIncrement(ins, iLocal);
            ins.Add(check);
            ins.Add(Instruction.Create(OpCodes.Ldloc, byteCountLocal));
            ins.Add(Instruction.Create(OpCodes.Blt, head));
        }

        private static void EmitZeroCharArray(IList<Instruction> ins, Local charsLocal, Local charCountLocal, Local iLocal)
        {
            var head = Instruction.Create(OpCodes.Ldloc, charsLocal);
            var check = Instruction.Create(OpCodes.Ldloc, iLocal);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Br, check));

            ins.Add(head);
            ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stelem_I2));

            EmitIncrement(ins, iLocal);
            ins.Add(check);
            ins.Add(Instruction.Create(OpCodes.Ldloc, charCountLocal));
            ins.Add(Instruction.Create(OpCodes.Blt, head));
        }

        private static void EmitIncrement(IList<Instruction> ins, Local iLocal)
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            ins.Add(Instruction.Create(OpCodes.Add));
            ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        }

        private static void EmitXorShiftRight(IList<Instruction> ins, Local sLocal, int shift)
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
            ins.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
            ins.Add(Instruction.CreateLdcI4(shift));
            ins.Add(Instruction.Create(OpCodes.Shr_Un));
            ins.Add(Instruction.Create(OpCodes.Xor));
            ins.Add(Instruction.Create(OpCodes.Stloc, sLocal));
        }

        private static void EmitMulConst(IList<Instruction> ins, Local sLocal, int factor)
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
            ins.Add(Instruction.CreateLdcI4(factor));
            ins.Add(Instruction.Create(OpCodes.Mul));
            ins.Add(Instruction.Create(OpCodes.Stloc, sLocal));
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
        HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings,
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

            if (protectedXamlStrings is not null && protectedXamlStrings.Contains((method, instructions[i])))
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
        private readonly (int XorKey, int Offset)[]? _variantParams;
        private readonly FieldDef[]? _indexXorFields;
        private int _cctorPrefixCount;
        private int _cctorPrefixLocalCount;
        private bool _initializedAtOrigin;
        private readonly InlineStringPool? _inlinePool;
        private readonly UnmanagedStringPool? _unmanagedPool;
        private readonly HashSet<MethodDef> _skippedMethods;
        private readonly HashSet<(MethodDef Method, Instruction Instruction)>? _protectedXamlStrings;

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
            (int XorKey, int Offset)[] variantParams,
            FieldDef[] indexXorFields,
            int cctorPrefixCount,
            int cctorPrefixLocalCount,
            bool initializedAtOrigin,
            HashSet<MethodDef> skippedMethods,
            HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings)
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
            _variantParams = variantParams;
            _indexXorFields = indexXorFields;
            _cctorPrefixCount = cctorPrefixCount;
            _cctorPrefixLocalCount = cctorPrefixLocalCount;
            _initializedAtOrigin = initializedAtOrigin;
            _skippedMethods = skippedMethods;
            _protectedXamlStrings = protectedXamlStrings;
        }

        internal PendingFallback(
            ModuleDef module,
            PipelineContext context,
            StringEncryptionSettings settings,
            InlineStringPool inlinePool,
            HashSet<MethodDef> skippedMethods,
            HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings)
        {
            _module = module;
            _context = context;
            _settings = settings;
            _inlinePool = inlinePool;
            _skippedMethods = skippedMethods;
            _protectedXamlStrings = protectedXamlStrings;
        }

        internal PendingFallback(
            ModuleDef module,
            PipelineContext context,
            StringEncryptionSettings settings,
            UnmanagedStringPool unmanagedPool,
            byte[] key,
            bool initializedAtOrigin,
            HashSet<MethodDef> skippedMethods,
            HashSet<(MethodDef Method, Instruction Instruction)>? protectedXamlStrings)
        {
            _module = module;
            _context = context;
            _settings = settings;
            _unmanagedPool = unmanagedPool;
            _key = key;
            _initializedAtOrigin = initializedAtOrigin;
            _skippedMethods = skippedMethods;
            _protectedXamlStrings = protectedXamlStrings;
        }

        public int EncryptDroppedMethods(IEnumerable<MethodDef> droppedMethods, CancellationToken cancellationToken)
        {
            var added = 0;
            if (_unmanagedPool is not null)
            {
                foreach (var method in droppedMethods)
                {
                    if (!_skippedMethods.Remove(method) || !method.HasBody)
                        continue;

                    added += EncryptMethodStringsUnmanaged(method, _settings, _unmanagedPool, _protectedXamlStrings, cancellationToken);
                }

                if (added > 0 && _unmanagedPool.HasEntries)
                {
                    if (!_initializedAtOrigin)
                    {
                        if (_context.AntiTamperUnmaskMethod is { } unmaskMethod &&
                            _context.IntegrityBridgeSecret is { Length: 32 } bridgeSecret)
                        {
                            var oldCctor = _unmanagedPool.Type.FindMethod(".cctor");
                            if (oldCctor is not null)
                                _unmanagedPool.Type.Methods.Remove(oldCctor);
                            var cctor = _unmanagedPool.InitializeCctor(DecryptorIl.MaskKey(_key!, bridgeSecret));
                            AntiTamperObfuscator.InjectUnmaskCall(cctor, _unmanagedPool.KeyField, unmaskMethod);
                        }
                        _initializedAtOrigin = true;
                    }

                    _unmanagedPool.FinalizeBlobAndRegister(_context);
                }

                return added;
            }

            if (_inlinePool is not null)
            {
                foreach (var method in droppedMethods)
                {
                    if (!_skippedMethods.Remove(method) || !method.HasBody)
                        continue;

                    added += EncryptMethodStringsInline(method, _settings, _inlinePool, _protectedXamlStrings, cancellationToken);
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
                    _protectedXamlStrings,
                    cancellationToken);
            }

            if (added > 0 && _decryptorType is not null)
            {
                if (!_initializedAtOrigin &&
                    _keyField is not null &&
                    _key is not null &&
                    _variantParams is not null &&
                    _indexXorFields is not null &&
                    _context.AntiTamperUnmaskMethod is { } unmaskMethod &&
                    _context.IntegrityBridgeSecret is { Length: 32 } bridgeSecret)
                {
                    var oldCctor = _decryptorType.FindMethod(".cctor");
                    if (oldCctor is not null)
                        _decryptorType.Methods.Remove(oldCctor);
                    var cctor = InitializeDecryptorCctor(
                        _module,
                        _decryptorType,
                        _keyField,
                        DecryptorIl.MaskKey(_key, bridgeSecret),
                        _variantParams,
                        _indexXorFields,
                        out _cctorPrefixCount,
                        out _cctorPrefixLocalCount);
                    if (!_module.Types.Contains(_decryptorType))
                        RuntimeInjection.AddType(_context, _decryptorType);
                    StoreEncryptedStrings(_module, _decryptorType, _encryptedStrings!, _cctorPrefixCount, _cctorPrefixLocalCount);
                    AntiTamperObfuscator.InjectUnmaskCall(cctor, _keyField, unmaskMethod);
                    _initializedAtOrigin = true;
                }
                else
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
                    _initializedAtOrigin = true;
                }
            }

            return added;
        }
    }

    private static TypeDef CreateResourceOnlyDecryptorType(
        ModuleDef module,
        EncryptionAlgorithm algorithm,
        out FieldDef keyField)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<StringDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        var bytesDecrypt = algorithm == EncryptionAlgorithm.Aes256
            ? DecryptorIl.CreateAesDecryptBytes(module, "AesDecrypt", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateSaltedXorDecryptBytes(module, "XorDecrypt", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);
        typeDef.Methods.Add(DecryptorIl.CreateUtf16ToString(module));
        return typeDef;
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

    internal const int ResourceCipherTagLength = 6;

    /// <summary>
    /// Derives a deterministic, per-build 6-character sentinel tag from <paramref name="key"/>
    /// (<c>'\u0001'</c> plus five private-use characters in <c>U+E000..U+E0FF</c> from <c>SHA-256(key)</c>)
    /// so encrypted <c>.resources</c> strings carry no fixed global signature across builds.
    /// </summary>
    internal static string DeriveResourceCipherTag(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(key, hash);

        Span<char> tagChars = stackalloc char[ResourceCipherTagLength];
        tagChars[0] = '\u0001';
        for (var i = 0; i < ResourceCipherTagLength - 1; i++)
            tagChars[i + 1] = (char)(0xE000 + hash[i]);

        return new string(tagChars);
    }

    private static bool IsAlreadyProtectedResourceString(string value, string currentTag)
    {
        if (value.StartsWith(currentTag, StringComparison.Ordinal))
            return true;

        // Recognize prior-build 6-char sentinel tags ('\u0001' + 5 chars in U+E000..U+E0FF)
        // followed by a valid Base64 payload of >= 8 bytes (minimum SaltedXOR/AES ciphertext size, including MinStringLength = 0 empty strings)
        // so re-obfuscating protected output does not double-wrap already-encrypted resources.
        if (value.Length < 18 || value[0] != '\u0001')
            return false;

        for (var i = 1; i < ResourceCipherTagLength; i++)
        {
            if (value[i] is < '\uE000' or > '\uE0FF')
                return false;
        }

        var payload = value.AsSpan(ResourceCipherTagLength);
        if (payload.Length % 4 != 0)
            return false;

        foreach (var ch in payload)
        {
            if (ch is ' ' or '\t' or '\r' or '\n')
                return false;
        }

        Span<byte> decoded = payload.Length <= 512
            ? stackalloc byte[384]
            : new byte[(payload.Length / 4) * 3];
        return Convert.TryFromBase64Chars(payload, decoded, out var bytesWritten) && bytesWritten >= 8;
    }

    private bool EncryptResourceStrings(
        ModuleDef module,
        TypeDef decryptorType,
        byte[] key,
        StringEncryptionSettings settings,
        ObfuscationStatistics stats,
        PipelineContext context)
    {
        var resourceCipherTag = DeriveResourceCipherTag(key);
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
                data, key, resourceCipherTag, settings, out var rewritten, out var count, out var alreadyProtected, out var error);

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
            RewriteResourceManagerGetString(module, decryptorType, resourceCipherTag, context);

        return encryptedAny;
    }

    private static bool TryEncryptResourceFile(
        byte[] data,
        byte[] key,
        string resourceCipherTag,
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
                if (value is string prefixed && IsAlreadyProtectedResourceString(prefixed, resourceCipherTag))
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
                        resourceCipherTag + Convert.ToBase64String(encryptedBytes));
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

    private static void RewriteResourceManagerGetString(
        ModuleDef module,
        TypeDef decryptorType,
        string resourceCipherTag,
        PipelineContext context)
    {
        var bytesDecrypt = decryptorType.FindMethod("AesDecrypt") ?? decryptorType.FindMethod("XorDecrypt");
        var keyField = decryptorType.FindField("_k");
        if (bytesDecrypt == null || keyField == null)
            return;

        var utf16 = decryptorType.FindMethod("Utf16") ?? DecryptorIl.CreateUtf16ToString(module);
        if (!decryptorType.Methods.Contains(utf16))
            decryptorType.Methods.Add(utf16);
        var decode = CreateResourceStringDecode(module, bytesDecrypt, keyField, utf16, resourceCipherTag);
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
        ModuleDef module,
        MethodDef bytesDecrypt,
        FieldDef keyField,
        MethodDef utf16ToString,
        string resourceCipherTag)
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
        body.Instructions.Add(Instruction.CreateLdcI4(resourceCipherTag.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, retPlain));
        for (var idx = 0; idx < resourceCipherTag.Length; idx++)
        {
            var charMask = RandomNumberGenerator.GetInt32(0x1000, 0xFFFF);
            var maskedChar = resourceCipherTag[idx] ^ charMask;
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
            body.Instructions.Add(Instruction.CreateLdcI4(idx));
            body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getChars));
            body.Instructions.Add(Instruction.CreateLdcI4(maskedChar));
            body.Instructions.Add(Instruction.CreateLdcI4(charMask));
            body.Instructions.Add(Instruction.Create(OpCodes.Xor));
            body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retPlain));
        }

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.CreateLdcI4(resourceCipherTag.Length));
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
