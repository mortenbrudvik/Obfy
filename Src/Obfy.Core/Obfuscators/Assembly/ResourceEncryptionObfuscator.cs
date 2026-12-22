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
/// Encrypts embedded resources in .NET assemblies.
/// </summary>
public class ResourceEncryptionObfuscator : IObfuscator
{
    private readonly ILogger<ResourceEncryptionObfuscator> _logger;

    public ResourceEncryptionObfuscator(ILogger<ResourceEncryptionObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "ResourceEncryption";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.ResourceEncryption;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.ResourceEncryption.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.ResourceEncryption;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting resource encryption with algorithm {Algorithm}", settings.Algorithm);

        try
        {
            if (ContainsObfyResourceLoader(module))
            {
                // The runtime loader decrypts ONE layer and the call sites already point at the first
                // loader, so encrypting again would hand the inner ciphertext to the app. Leave it alone.
                const string alreadyEncrypted =
                    "ResourceEncryption: the input already carries Obfy resource encryption (it looks like Obfy output); " +
                    "its resources were not encrypted again.";
                context.Warnings.Add(alreadyEncrypted);
                _logger.LogWarning("{Warning}", alreadyEncrypted);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            // Generate encryption key
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);

            // Names of the resources we actually encrypt; the injected loader decrypts only these
            // and passes any other resource stream through untouched.
            var encryptedResourceNames = new List<string>();

            var skipXamlResources = context.Settings.SymbolRenaming.Enabled &&
                                    context.Settings.SymbolRenaming.RewriteXaml;

            for (var i = 0; i < module.Resources.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (module.Resources[i] is not EmbeddedResource embeddedResource)
                {
                    context.Warnings.Add(
                        $"ResourceEncryption: '{module.Resources[i].Name}' is not an embedded resource and cannot be encrypted.");
                    continue;
                }

                var resourceName = embeddedResource.Name.String;

                if (!ShouldEncrypt(resourceName, settings, skipXamlResources))
                {
                    context.SkippedItems.Add(SkippedItem.ResourceExcluded(resourceName));
                    _logger.LogDebug("Skipping resource {Name} (excluded by pattern)", resourceName);
                    continue;
                }

                // Get original data
                var data = embeddedResource.CreateReader().ToArray();

                // Derive a resource-specific key and encrypt data in place so no plaintext remains.
                var resourceKey = DeriveResourceKey(key, resourceName);
                var encrypted = settings.Algorithm == EncryptionAlgorithm.Xor
                    ? EncryptionHelper.EncryptBytesSaltedXor(data, resourceKey)
                    : EncryptionHelper.EncryptBytes(data, resourceKey, settings.Algorithm);

                module.Resources[i] = new EmbeddedResource(
                    embeddedResource.Name,
                    encrypted,
                    embeddedResource.Attributes);

                encryptedResourceNames.Add(resourceName);
                stats.ResourcesEncrypted++;
                _logger.LogDebug("Encrypted resource {Name} ({Size} bytes)", resourceName, data.Length);
            }

            if (encryptedResourceNames.Count > 0)
            {
                // Inject decryptor type and rewrite resource loads to decrypt on the fly
                InjectDecryptorType(module, key, settings.Algorithm, encryptedResourceNames, context);

                _logger.LogInformation("Encrypted {Count} resources", stats.ResourcesEncrypted);
            }
            else
            {
                _logger.LogInformation("No resources found to encrypt");
            }

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Resource encryption failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Resource encryption failed: {ex.Message}", ex));
        }
    }

    /// <summary>
    /// Whether the module already holds the loader this pass injects: a static
    /// class (<c>IsAbstract &amp;&amp; IsSealed</c>) with static <c>byte[]</c> and <c>long[]</c>
    /// (or legacy <c>string[]</c>) fields and a static <c>Stream (Assembly, string)</c> method
    /// that reads both fields, calls <c>GetManifestResourceStream</c>, and wraps the decrypted
    /// bytes with <c>new MemoryStream(byte[])</c>. Matched by shape, not by name, because symbol
    /// renaming changes the helper type, field and method names of a protected assembly.
    /// </summary>
    internal static bool ContainsObfyResourceLoader(ModuleDef module)
    {
        foreach (var type in module.GetTypes())
        {
            if (!type.IsAbstract || !type.IsSealed)
                continue;

            if (!HasStaticArrayField(type, ElementType.U1) ||
                (!HasStaticArrayField(type, ElementType.I8) && !HasStaticArrayField(type, ElementType.String)))
            {
                continue;
            }

            foreach (var method in type.Methods)
            {
                if (!method.IsStatic || !method.HasBody || !HasLoaderSignature(method.MethodSig))
                    continue;

                var callsGetStream = false;
                var wrapsBytes = false;
                var readsByteArrayField = false;
                var readsNameTableField = false;
                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.OpCode == OpCodes.Ldsfld && instr.Operand is IField field &&
                        ReferenceEquals(field.DeclaringType, type) &&
                        field.FieldSig?.Type is SZArraySig arraySig)
                    {
                        var elemType = arraySig.Next?.ElementType;
                        if (elemType == ElementType.U1)
                            readsByteArrayField = true;
                        else if (elemType is ElementType.I8 or ElementType.String)
                            readsNameTableField = true;
                        continue;
                    }

                    if (instr.Operand is not IMethod called)
                        continue;

                    if ((instr.OpCode == OpCodes.Callvirt || instr.OpCode == OpCodes.Call) &&
                        called.Name == "GetManifestResourceStream" &&
                        called.DeclaringType?.FullName is "System.Reflection.Assembly" or "System.Reflection.RuntimeAssembly")
                    {
                        callsGetStream = true;
                    }
                    else if (instr.OpCode == OpCodes.Newobj &&
                             called.DeclaringType?.Name == "MemoryStream" &&
                             called.MethodSig?.Params.Count == 1 &&
                             called.MethodSig.Params[0].ElementType == ElementType.SZArray)
                    {
                        wrapsBytes = true;
                    }
                }

                if (callsGetStream && wrapsBytes && readsByteArrayField && readsNameTableField)
                    return true;
            }
        }

        return false;
    }

    private static bool HasStaticArrayField(TypeDef type, ElementType elementType)
    {
        foreach (var field in type.Fields)
        {
            if (field.IsStatic &&
                field.FieldSig?.Type is SZArraySig arraySig &&
                arraySig.Next?.ElementType == elementType)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasLoaderSignature(MethodSig? sig) =>
        sig is { Params.Count: 2 } &&
        sig.RetType.FullName == "System.IO.Stream" &&
        sig.Params[0].FullName == "System.Reflection.Assembly" &&
        sig.Params[1].ElementType == ElementType.String;

    private bool ShouldEncrypt(string resourceName, ResourceEncryptionSettings settings, bool skipXamlResources)
    {
        // Packed dependency payloads must stay plaintext for Assembly.Load, even if the user
        // overwrites excludePatterns and drops the default "Obfy.Embedded.*" entry.
        if (resourceName.StartsWith(DependencyEmbeddingObfuscator.ResourcePrefix, StringComparison.Ordinal))
            return false;

        // Leave embedded .xaml plaintext when SymbolRenaming will analyze and rewrite it at P50.
        if (skipXamlResources && resourceName.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            return false;

        // Check exclude patterns first (they take precedence)
        if (settings.ExcludePatterns.Any(p => MatchesPattern(resourceName, p)))
            return false;

        // Check include patterns
        return settings.IncludePatterns.Any(p => MatchesPattern(resourceName, p));
    }

    private static bool MatchesPattern(string name, string pattern) => WildcardMatcher.IsMatch(name, pattern);

    internal static byte[] DeriveResourceKey(byte[] masterKey, string resourceName)
    {
        var nameBytes = Encoding.UTF8.GetBytes(resourceName);
        var combined = new byte[masterKey.Length + nameBytes.Length];
        Buffer.BlockCopy(masterKey, 0, combined, 0, masterKey.Length);
        Buffer.BlockCopy(nameBytes, 0, combined, masterKey.Length, nameBytes.Length);
        using var sha = SHA256.Create();
        return sha.ComputeHash(combined);
    }

    internal static long ComputeSaltedNameHash(string name, long salt)
    {
        unchecked
        {
            var h = 14695981039346656037UL ^ (ulong)salt;
            for (var i = 0; i < name.Length; i++)
            {
                h ^= name[i];
                h *= 1099511628211UL;
            }

            h ^= (ulong)name.Length;
            h ^= h >> 30;
            h *= 0xBF58476D1CE4E5B9UL;
            h ^= h >> 27;
            h *= 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return (long)h;
        }
    }

    private static (long Salt, long[] Hashes) ComputeDistinctNameHashes(List<string> resourceNames)
    {
        var distinctCount = resourceNames.Distinct(StringComparer.Ordinal).Count();
        while (true)
        {
            var salt = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8));
            var hashes = new long[resourceNames.Count];
            var unique = new HashSet<long>(distinctCount);
            for (var i = 0; i < resourceNames.Count; i++)
            {
                hashes[i] = ComputeSaltedNameHash(resourceNames[i], salt);
                unique.Add(hashes[i]);
            }

            if (unique.Count == distinctCount)
                return (salt, hashes);
        }
    }

    private void InjectDecryptorType(
        ModuleDef module,
        byte[] key,
        EncryptionAlgorithm algorithm,
        List<string> encryptedResourceNames,
        PipelineContext context)
    {
        // Create internal static class for decryption
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<ResourceDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

        // Master key field
        var keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        // Salted 64-bit hashes of encrypted resource names (zero plaintext names in .cctor).
        var hashesField = new FieldDefUser(
            "_h",
            new FieldSig(new SZArraySig(module.CorLibTypes.Int64)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(hashesField);

        var (hashSalt, nameHashes) = ComputeDistinctNameHashes(encryptedResourceNames);

        // Algorithm-aware byte[] -> byte[] decryptor.
        var bytesDecrypt = algorithm == EncryptionAlgorithm.Aes256
            ? DecryptorIl.CreateAesDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateSaltedXorDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);

        var hashName = CreateHashNameMethod(module, hashSalt);
        typeDef.Methods.Add(hashName);

        var deriveKey = CreateDeriveKeyMethod(module);
        typeDef.Methods.Add(deriveKey);

        var loadResource = CreateLoadResourceStreamMethod(
            module, typeDef, bytesDecrypt, keyField, hashesField, hashName, deriveKey);
        typeDef.Methods.Add(loadResource);
        loadResource.Attributes = MethodAttributes.Assembly | MethodAttributes.Static;

        var loadTyped = CreateLoadResourceStreamTypedMethod(module, loadResource);
        typeDef.Methods.Add(loadTyped);

        var loadModule = CreateLoadResourceStreamModuleMethod(module, loadResource);
        typeDef.Methods.Add(loadModule);

        // Static constructor initializes the master key and salted resource-name hash table.
        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody { InitLocals = true };
        cctor.Body = cctorBody;
        var bridgeSecret = context.IntegrityBridgeSecret;
        var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
        DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, embeddedKey);

        cctorBody.Instructions.Add(Instruction.CreateLdcI4(nameHashes.Length));
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Int64.TypeDefOrRef));
        var hashInstructions = new Dictionary<string, List<Instruction>>(encryptedResourceNames.Count, StringComparer.Ordinal);
        for (var i = 0; i < nameHashes.Length; i++)
        {
            var hashInstr = Instruction.Create(OpCodes.Ldc_I8, nameHashes[i]);
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Dup));
            cctorBody.Instructions.Add(Instruction.CreateLdcI4(i));
            cctorBody.Instructions.Add(hashInstr);
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stelem_I8));
            if (!hashInstructions.TryGetValue(encryptedResourceNames[i], out var instrList))
            {
                instrList = new List<Instruction>(1);
                hashInstructions[encryptedResourceNames[i]] = instrList;
            }
            instrList.Add(hashInstr);
        }

        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stsfld, hashesField));
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);

        if (bridgeSecret is { Length: 32 })
            context.IntegrityBoundKeyFields.Add((cctor, keyField));

        context.ResourceDecryptorCctors[module] = cctor;
        context.ResourceRenameCallbacks[module] = (oldName, newName) =>
        {
            if (string.Equals(oldName, newName, StringComparison.Ordinal))
                return;
            if (!hashInstructions.Remove(oldName, out var instrList))
                return;

            for (var i = 0; i < module.Resources.Count; i++)
            {
                if (module.Resources[i] is EmbeddedResource embedded &&
                    string.Equals(embedded.Name.String, newName, StringComparison.Ordinal))
                {
                    var encrypted = embedded.CreateReader().ToArray();
                    var oldResourceKey = DeriveResourceKey(key, oldName);
                    var plain = algorithm == EncryptionAlgorithm.Xor
                        ? EncryptionHelper.DecryptBytesSaltedXor(encrypted, oldResourceKey)
                        : EncryptionHelper.DecryptBytes(encrypted, oldResourceKey, algorithm);

                    var newResourceKey = DeriveResourceKey(key, newName);
                    var reencrypted = algorithm == EncryptionAlgorithm.Xor
                        ? EncryptionHelper.EncryptBytesSaltedXor(plain, newResourceKey)
                        : EncryptionHelper.EncryptBytes(plain, newResourceKey, algorithm);

                    module.Resources[i] = new EmbeddedResource(
                        embedded.Name,
                        reencrypted,
                        embedded.Attributes);
                    break;
                }
            }

            var newHash = ComputeSaltedNameHash(newName, hashSalt);
            foreach (var instr in instrList)
                instr.Operand = newHash;

            if (hashInstructions.TryGetValue(newName, out var existingList))
                existingList.AddRange(instrList);
            else
                hashInstructions[newName] = instrList;

            cctor.Body?.UpdateInstructionOffsets();
        };
        RuntimeInjection.AddType(context, typeDef);

        if (RewriteResourceLoads(module, loadResource, loadTyped, loadModule, context) == 0)
        {
            context.Warnings.Add(
                "ResourceEncryption: resources were encrypted but no Assembly.GetManifestResourceStream(string) call sites were rewritten. Encrypted resources loaded any other way will be ciphertext.");
        }
    }

    private static MethodDef CreateHashNameMethod(ModuleDef module, long salt)
    {
        var stringType = FrameworkReferences.Type(module, "System", "String");
        var getLength = new MemberRefUser(module, "get_Length",
            MethodSig.CreateInstance(module.CorLibTypes.Int32), stringType);
        var getChars = new MemberRefUser(module, "get_Chars",
            MethodSig.CreateInstance(module.CorLibTypes.Char, module.CorLibTypes.Int32), stringType);

        var method = new MethodDefUser(
            "HashName",
            MethodSig.CreateStatic(module.CorLibTypes.Int64, module.CorLibTypes.String),
            MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var hLocal = new Local(module.CorLibTypes.Int64);
        var iLocal = new Local(module.CorLibTypes.Int32);
        var lenLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(hLocal);
        body.Variables.Add(iLocal);
        body.Variables.Add(lenLocal);

        var initSeed = unchecked((long)(14695981039346656037UL ^ (ulong)salt));
        var start = Instruction.Create(OpCodes.Ldc_I8, initSeed);

        // if (name == null) return 0L;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, start));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(start);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, hLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, lenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        var loopStart = Instruction.Create(OpCodes.Ldloc, hLocal);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getChars));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U8));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I8, 1099511628211L));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, hLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopStart));

        // h ^= (ulong)len;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, hLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U8));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, hLocal));

        // SplitMix64 finalizer
        EmitInt64XorShiftRight(body, hLocal, 30);
        EmitInt64MulConst(body, hLocal, unchecked((long)0xBF58476D1CE4E5B9UL));
        EmitInt64XorShiftRight(body, hLocal, 27);
        EmitInt64MulConst(body, hLocal, unchecked((long)0x94D049BB133111EBUL));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, hLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, hLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(31));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static void EmitInt64XorShiftRight(CilBody body, Local local, int shift)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, local));
        body.Instructions.Add(Instruction.CreateLdcI4(shift));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));
    }

    private static void EmitInt64MulConst(CilBody body, Local local, long factor)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I8, factor));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));
    }

    private static MethodDef CreateDeriveKeyMethod(ModuleDef module)
    {
        var encodingType = FrameworkReferences.Type(module, "System.Text", "Encoding");
        var bufferType = FrameworkReferences.Type(module, "System", "Buffer");
        var arrayType = FrameworkReferences.Type(module, "System", "Array");
        var sha256Type = FrameworkReferences.Type(module, "System.Security.Cryptography", "SHA256");
        var disposableType = FrameworkReferences.Type(module, "System", "IDisposable");

        var getUtf8 = new MemberRefUser(module, "get_UTF8",
            MethodSig.CreateStatic(new ClassSig(encodingType)), encodingType);
        var getBytes = new MemberRefUser(module, "GetBytes",
            MethodSig.CreateInstance(new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.String), encodingType);
        var blockCopy = new MemberRefUser(module, "BlockCopy",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                new ClassSig(arrayType),
                module.CorLibTypes.Int32,
                new ClassSig(arrayType),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            bufferType);
        var shaCreate = new MemberRefUser(module, "Create",
            MethodSig.CreateStatic(new ClassSig(sha256Type)), sha256Type);
        var computeHash = new MemberRefUser(module, "ComputeHash",
            MethodSig.CreateInstance(new SZArraySig(module.CorLibTypes.Byte), new SZArraySig(module.CorLibTypes.Byte)),
            sha256Type);
        var dispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void), disposableType);

        var method = new MethodDefUser(
            "DeriveKey",
            MethodSig.CreateStatic(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.String),
            MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var nameBytesLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var combinedLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var shaLocal = new Local(new ClassSig(sha256Type));
        var resultLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        body.Variables.Add(nameBytesLocal);
        body.Variables.Add(combinedLocal);
        body.Variables.Add(shaLocal);
        body.Variables.Add(resultLocal);

        // nameBytes = Encoding.UTF8.GetBytes(resourceName);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getUtf8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getBytes));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nameBytesLocal));

        // combined = new byte[masterKey.Length + nameBytes.Length];
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameBytesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, combinedLocal));

        // Buffer.BlockCopy(masterKey, 0, combined, 0, masterKey.Length);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, combinedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, blockCopy));

        // Buffer.BlockCopy(nameBytes, 0, combined, masterKey.Length, nameBytes.Length);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameBytesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, combinedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameBytesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, blockCopy));

        var tryStart = Instruction.Create(OpCodes.Call, shaCreate);
        var finallyStart = Instruction.Create(OpCodes.Ldloc, shaLocal);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var afterTry = Instruction.Create(OpCodes.Ldloc, resultLocal);

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, shaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, shaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, combinedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, computeHash));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, endFinally));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, shaLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));
        body.Instructions.Add(endFinally);

        body.Instructions.Add(afterTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = afterTry
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    /// <summary>
    /// Emits <c>static Stream LoadResourceStream(Assembly asm, string name)</c>. It fetches the
    /// manifest resource stream, and if <c>HashName(name)</c> matches one of the encrypted resource
    /// hashes, derives the resource-specific key and decrypts the stream into a new MemoryStream;
    /// otherwise the original stream is returned unchanged.
    /// </summary>
    private static MethodDef CreateLoadResourceStreamMethod(
        ModuleDef module,
        TypeDef decryptorType,
        MethodDef bytesDecrypt,
        FieldDef keyField,
        FieldDef hashesField,
        MethodDef hashNameMethod,
        MethodDef deriveKeyMethod)
    {
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");
        var memoryStreamType = FrameworkReferences.Type(module, "System.IO", "MemoryStream");
        var assemblyType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var typeType = FrameworkReferences.Type(module, "System", "Type");
        var runtimeTypeHandleType = FrameworkReferences.Type(module, "System", "RuntimeTypeHandle");

        var method = new MethodDefUser(
            "LoadResourceStream",
            MethodSig.CreateStatic(new ClassSig(streamType), new ClassSig(assemblyType), module.CorLibTypes.String),
            MethodAttributes.Public | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var streamLocal = new Local(new ClassSig(streamType));
        var bufferLocal = new Local(new ClassSig(memoryStreamType));
        var resultLocal = new Local(new ClassSig(streamType));
        var iLocal = new Local(module.CorLibTypes.Int32);
        var nameHashLocal = new Local(module.CorLibTypes.Int64);
        body.Variables.Add(streamLocal);
        body.Variables.Add(bufferLocal);
        body.Variables.Add(resultLocal);
        body.Variables.Add(iLocal);
        body.Variables.Add(nameHashLocal);

        var getStream = new MemberRefUser(module, "GetManifestResourceStream",
            MethodSig.CreateInstance(new ClassSig(streamType), module.CorLibTypes.String), assemblyType);
        var getTypeFromHandle = new MemberRefUser(module, "GetTypeFromHandle",
            MethodSig.CreateStatic(new ClassSig(typeType), new ValueTypeSig(runtimeTypeHandleType)), typeType);
        var getTypeAssembly = new MemberRefUser(module, "get_Assembly",
            MethodSig.CreateInstance(new ClassSig(assemblyType)), typeType);
        var copyTo = new MemberRefUser(module, "CopyTo",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new ClassSig(streamType)), streamType);
        var dispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            FrameworkReferences.Type(module, "System", "IDisposable"));
        var toArray = new MemberRefUser(module, "ToArray",
            MethodSig.CreateInstance(new SZArraySig(module.CorLibTypes.Byte)), memoryStreamType);
        var msByteCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Byte)), memoryStreamType);
        var msEmptyCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void), memoryStreamType);

        var checkEncryptedNames = Instruction.Create(OpCodes.Ldarg_1);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var loopBody = Instruction.Create(OpCodes.Ldsfld, hashesField);
        var encrypted = Instruction.Create(OpCodes.Ldloc, streamLocal);
        var readAndDecrypt = Instruction.Create(OpCodes.Newobj, msEmptyCtor);

        // stream = asm.GetManifestResourceStream(name);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getStream));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, streamLocal));

        // Only decrypt resources belonging to this assembly; foreign assembly streams pass through untouched.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, decryptorType));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getTypeFromHandle));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getTypeAssembly));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, checkEncryptedNames));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // nameHash = HashName(name);
        // for (i = 0; i < _h.Length; i++) if (_h[i] == nameHash) goto encrypted;
        body.Instructions.Add(checkEncryptedNames); // ldarg.1
        body.Instructions.Add(Instruction.Create(OpCodes.Call, hashNameMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nameHashLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopBody); // ldsfld _h
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameHashLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, encrypted));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck); // ldloc i
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, hashesField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        // not encrypted -> return original stream unchanged
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // encrypted: if (stream == null) return null;
        body.Instructions.Add(encrypted); // ldloc stream
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, readAndDecrypt));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // try { buffer = new MemoryStream(); stream.CopyTo(buffer);
        //       result = new MemoryStream(D(buffer.ToArray(), DeriveKey(_k, name))); }
        // finally { stream?.Dispose(); buffer?.Dispose(); }
        var finallyStart = Instruction.Create(OpCodes.Ldloc, streamLocal);
        var checkBuffer = Instruction.Create(OpCodes.Ldloc, bufferLocal);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var returnResult = Instruction.Create(OpCodes.Ldloc, resultLocal);

        body.Instructions.Add(readAndDecrypt); // newobj MemoryStream()
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bufferLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufferLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, copyTo));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufferLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, toArray));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, deriveKeyMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, msByteCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, returnResult));

        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, checkBuffer));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));

        body.Instructions.Add(checkBuffer);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, endFinally));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufferLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));
        body.Instructions.Add(endFinally);

        body.Instructions.Add(returnResult);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = readAndDecrypt,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = returnResult
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateLoadResourceStreamTypedMethod(ModuleDef module, MethodDef loadResource)
    {
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");
        var assemblyType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var typeType = FrameworkReferences.Type(module, "System", "Type");
        var stringType = FrameworkReferences.Type(module, "System", "String");

        var method = new MethodDefUser(
            "LoadResourceStreamTyped",
            MethodSig.CreateStatic(
                new ClassSig(streamType),
                new ClassSig(assemblyType),
                new ClassSig(typeType),
                module.CorLibTypes.String),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var nameLocal = new Local(module.CorLibTypes.String);
        body.Variables.Add(nameLocal);

        var getNamespace = new MemberRefUser(module, "get_Namespace",
            MethodSig.CreateInstance(module.CorLibTypes.String), typeType);
        var isNullOrEmpty = new MemberRefUser(module, "IsNullOrEmpty",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String), stringType);
        var concat = new MemberRefUser(module, "Concat",
            MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.String, module.CorLibTypes.String, module.CorLibTypes.String),
            stringType);

        var returnNameOnly = Instruction.Create(OpCodes.Ldarg_0);
        var checkNamespace = Instruction.Create(OpCodes.Ldarg_1);
        var concatNames = Instruction.Create(OpCodes.Ldarg_0);

        // if (type == null) return Load(asm, name);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, checkNamespace));
        body.Instructions.Add(returnNameOnly);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, loadResource));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // ns = type.Namespace; if (string.IsNullOrEmpty(ns)) return Load(asm, name);
        body.Instructions.Add(checkNamespace);
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getNamespace));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isNullOrEmpty));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, returnNameOnly));

        // if (name == null) return Load(asm, ns);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, concatNames));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, loadResource));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // return Load(asm, ns + "." + name);
        body.Instructions.Add(concatNames);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "."));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, concat));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, loadResource));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateLoadResourceStreamModuleMethod(ModuleDef module, MethodDef loadResource)
    {
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");
        var moduleType = FrameworkReferences.Type(module, "System.Reflection", "Module");
        var assemblyType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");

        var method = new MethodDefUser(
            "LoadResourceStreamModule",
            MethodSig.CreateStatic(new ClassSig(streamType), new ClassSig(moduleType), module.CorLibTypes.String),
            MethodAttributes.Assembly | MethodAttributes.Static);
        var body = new CilBody();
        method.Body = body;

        var getAssembly = new MemberRefUser(module, "get_Assembly",
            MethodSig.CreateInstance(new ClassSig(assemblyType)), moduleType);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getAssembly));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, loadResource));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static int RewriteResourceLoads(
        ModuleDef module,
        MethodDef loadResource,
        MethodDef loadTyped,
        MethodDef loadModule,
        PipelineContext context)
    {
        var rewritten = 0;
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

                    if (called.Name != "GetManifestResourceStream")
                        continue;

                    var declaringFullName = called.DeclaringType?.FullName;
                    var isAssembly = declaringFullName is "System.Reflection.Assembly" or "System.Reflection.RuntimeAssembly";
                    var isModule = declaringFullName is "System.Reflection.Module" or "System.Reflection.RuntimeModule";
                    if (!isAssembly && !isModule)
                        continue;

                    var isPrefixedNonTail = false;
                    if (i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1]))
                    {
                        var isValidTail = instructions[i - 1].OpCode == OpCodes.Tailcall &&
                            !(i > 1 && ObfuscatorHelpers.IsPrefix(instructions[i - 2])) &&
                            i + 1 < instructions.Count &&
                            instructions[i + 1].OpCode == OpCodes.Ret;
                        if (!isValidTail)
                            isPrefixedNonTail = true;
                    }

                    var sig = called.MethodSig;
                    if (!isPrefixedNonTail && sig is { HasThis: true })
                    {
                        if (isAssembly &&
                            sig.Params.Count == 1 &&
                            sig.Params[0].RemovePinnedAndModifiers().ElementType == ElementType.String)
                        {
                            instr.OpCode = OpCodes.Call;
                            instr.Operand = loadResource;
                            modified = true;
                            rewritten++;
                            continue;
                        }

                        if (isAssembly &&
                            sig.Params.Count == 2 &&
                            sig.Params[0].RemovePinnedAndModifiers().FullName == "System.Type" &&
                            sig.Params[1].RemovePinnedAndModifiers().ElementType == ElementType.String)
                        {
                            instr.OpCode = OpCodes.Call;
                            instr.Operand = loadTyped;
                            modified = true;
                            rewritten++;
                            continue;
                        }

                        if (isModule &&
                            sig.Params.Count == 1 &&
                            sig.Params[0].RemovePinnedAndModifiers().ElementType == ElementType.String)
                        {
                            instr.OpCode = OpCodes.Call;
                            instr.Operand = loadModule;
                            modified = true;
                            rewritten++;
                            continue;
                        }
                    }

                    context.Warnings.Add(
                        $"ResourceEncryption: {method.FullName} calls {called.FullName}, which is not rewritten. Encrypted resources loaded this way will be ciphertext.");
                }

                if (modified)
                    method.Body.UpdateInstructionOffsets();
            }
        }

        return rewritten;
    }
}
