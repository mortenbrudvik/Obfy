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
            // Generate encryption key for this assembly
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);
            var indexXor = Random.Shared.Next(0x100, int.MaxValue) | 1;

            // Store key and encrypted strings for decryptor injection (deduplicated per literal)
            var encryptedStrings = new List<byte[]>();
            var stringIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);

            // Build decryptor type with several entry points so a single Decrypt(int) is not a
            // decompiler signature for every string. Defer adding to module until count > 0.
            var decryptorType = CreateDecryptorType(
                module, key, settings.Algorithm, indexXor, out var cctorPrefixCount, out var cctorPrefixLocalCount);
            var decryptMethods = decryptorType.Methods
                .Where(m => m.MethodSig?.RetType.ElementType == ElementType.String
                    && m.MethodSig.Params.Count == 1
                    && m.MethodSig.Params[0].ElementType == ElementType.I4)
                .ToList();
            if (decryptMethods.Count == 0)
                throw new InvalidOperationException("String decryptor was not injected.");

            var skipVirtualized = VirtualizationObfuscator.IsActive(context.Settings)
                ? VirtualizationObfuscator.SelectSet(context)
                : null;
            var skippedForVm = skipVirtualized is { Count: > 0 } ? new HashSet<MethodDef>() : null;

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
                            method, key, settings, indexXor, encryptedStrings, stringIndexMap, decryptMethods, cancellationToken);
                    }
                }
            }

            var encryptedResources = settings.EncryptResourceStrings
                && EncryptResourceStrings(module, decryptorType, key, settings, stats, context);

            if (encryptedStrings.Count > 0 || encryptedResources)
            {
                RuntimeInjection.AddType(context, decryptorType);
                StoreEncryptedStrings(module, decryptorType, encryptedStrings, cctorPrefixCount, cctorPrefixLocalCount);
            }

            if (skippedForVm is { Count: > 0 } && settings.EncryptConstantStrings)
            {
                context.StringEncryptionFallback = new PendingFallback(
                    module, context, decryptorType, key, settings, indexXor,
                    encryptedStrings, stringIndexMap, decryptMethods, cctorPrefixCount, cctorPrefixLocalCount, skippedForVm);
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

    private static int EncryptMethodStrings(
        MethodDef method,
        byte[] key,
        StringEncryptionSettings settings,
        int indexXor,
        List<byte[]> encryptedStrings,
        Dictionary<string, int> stringIndexMap,
        IReadOnlyList<MethodDef> decryptMethods,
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
                var encrypted = EncryptionHelper.Encrypt(originalString, key, settings.Algorithm);
                index = encryptedStrings.Count;
                encryptedStrings.Add(encrypted);
                stringIndexMap[originalString] = index;
            }

            var originalInstr = instructions[i];
            ObfuscatorHelpers.SetLdcI4(originalInstr, index ^ indexXor);
            var decryptMethod = decryptMethods[index % decryptMethods.Count];
            instructions.Insert(i + 1, Instruction.Create(OpCodes.Call, decryptMethod));
            i++;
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

    internal sealed class PendingFallback
    {
        private readonly ModuleDef _module;
        private readonly PipelineContext _context;
        private readonly TypeDef _decryptorType;
        private readonly byte[] _key;
        private readonly StringEncryptionSettings _settings;
        private readonly int _indexXor;
        private readonly List<byte[]> _encryptedStrings;
        private readonly Dictionary<string, int> _stringIndexMap;
        private readonly IReadOnlyList<MethodDef> _decryptMethods;
        private readonly int _cctorPrefixCount;
        private readonly int _cctorPrefixLocalCount;
        private readonly HashSet<MethodDef> _skippedMethods;

        public PendingFallback(
            ModuleDef module,
            PipelineContext context,
            TypeDef decryptorType,
            byte[] key,
            StringEncryptionSettings settings,
            int indexXor,
            List<byte[]> encryptedStrings,
            Dictionary<string, int> stringIndexMap,
            IReadOnlyList<MethodDef> decryptMethods,
            int cctorPrefixCount,
            int cctorPrefixLocalCount,
            HashSet<MethodDef> skippedMethods)
        {
            _module = module;
            _context = context;
            _decryptorType = decryptorType;
            _key = key;
            _settings = settings;
            _indexXor = indexXor;
            _encryptedStrings = encryptedStrings;
            _stringIndexMap = stringIndexMap;
            _decryptMethods = decryptMethods;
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

                added += EncryptMethodStrings(
                    method, _key, _settings, _indexXor, _encryptedStrings, _stringIndexMap, _decryptMethods, cancellationToken);
            }

            if (added > 0)
            {
                if (!_module.Types.Contains(_decryptorType))
                    RuntimeInjection.AddType(_context, _decryptorType);
                StoreEncryptedStrings(_module, _decryptorType, _encryptedStrings, _cctorPrefixCount, _cctorPrefixLocalCount);
            }

            return added;
        }
    }

    private static TypeDef CreateDecryptorType(
        ModuleDef module,
        byte[] key,
        EncryptionAlgorithm algorithm,
        int indexXor,
        out int cctorPrefixCount,
        out int cctorPrefixLocalCount)
    {
        // Create internal static class for decryption
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<StringDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

        // Add key field
        var keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        var stringsField = new FieldDefUser(
            "_s",
            new FieldSig(new SZArraySig(new SZArraySig(module.CorLibTypes.Byte))),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(stringsField);

        // Add cache field for decrypted strings
        var cacheField = new FieldDefUser(
            "_c",
            new FieldSig(new SZArraySig(module.CorLibTypes.String)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(cacheField);

        var indexXorField = new FieldDefUser(
            "_x",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(indexXorField);

        var bytesDecrypt = algorithm == EncryptionAlgorithm.Aes256
            ? DecryptorIl.CreateAesDecryptBytes(module, "AesDecrypt", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateXorDecryptBytes(module, "XorDecrypt", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);
        var utf16 = DecryptorIl.CreateUtf16ToString(module);
        typeDef.Methods.Add(utf16);

        const int variantCount = 3;
        for (var v = 0; v < variantCount; v++)
        {
            var name = v == 0 ? "Decrypt" : "Decrypt" + (v + 1);
            typeDef.Methods.Add(DecryptorIl.CreateStringDecrypt(
                module, keyField, stringsField, cacheField, indexXorField, bytesDecrypt, utf16, name));
        }

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var body = new CilBody { InitLocals = true };
        cctor.Body = body;
        DecryptorIl.EmitEncodedKey(body, module, keyField, key);
        body.Instructions.Add(Instruction.CreateLdcI4(indexXor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, indexXorField));
        cctorPrefixCount = body.Instructions.Count;
        cctorPrefixLocalCount = body.Variables.Count;
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);

        return typeDef;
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
                if (value is string prefixed && prefixed.Length >= settings.MinStringLength &&
                    prefixed[0] == ResourceCipherPrefix)
                {
                    // Already Obfy ciphertext (a second pass over protected output): keep it as is.
                    alreadyProtected++;
                    writer.AddResource(enumerator.Key.ToString()!, value);
                }
                else if (value is string s && s.Length >= settings.MinStringLength)
                {
                    writer.AddResource(
                        enumerator.Key.ToString()!,
                        ResourceCipherPrefix + EncryptionHelper.EncryptToBase64(s, key, settings.Algorithm));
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
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, retPlain));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getChars));
        body.Instructions.Add(Instruction.CreateLdcI4(ResourceCipherPrefix));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retPlain));

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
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
