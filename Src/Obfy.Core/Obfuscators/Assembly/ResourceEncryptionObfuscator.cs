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

                if (!ShouldEncrypt(resourceName, settings))
                {
                    context.SkippedItems.Add(SkippedItem.ResourceExcluded(resourceName));
                    _logger.LogDebug("Skipping resource {Name} (excluded by pattern)", resourceName);
                    continue;
                }

                // Get original data
                var data = embeddedResource.CreateReader().ToArray();

                // Encrypt data and replace the resource in place so no plaintext remains in the assembly.
                var encrypted = EncryptionHelper.EncryptBytes(data, key, settings.Algorithm);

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
    /// class (<c>IsAbstract &amp;&amp; IsSealed</c>) with static <c>byte[]</c> and <c>string[]</c>
    /// fields and a static <c>Stream (Assembly, string)</c> method that reads both fields,
    /// calls <c>GetManifestResourceStream</c>, and wraps the decrypted bytes with
    /// <c>new MemoryStream(byte[])</c>. Matched by shape, not by name, because symbol
    /// renaming changes the helper type, field and method names of a protected assembly.
    /// </summary>
    internal static bool ContainsObfyResourceLoader(ModuleDef module)
    {
        foreach (var type in module.GetTypes())
        {
            if (!type.IsAbstract || !type.IsSealed)
                continue;

            if (!HasStaticArrayField(type, ElementType.U1) || !HasStaticArrayField(type, ElementType.String))
                continue;

            foreach (var method in type.Methods)
            {
                if (!method.IsStatic || !method.HasBody || !HasLoaderSignature(method.MethodSig))
                    continue;

                var callsGetStream = false;
                var wrapsBytes = false;
                var readsByteArrayField = false;
                var readsStringArrayField = false;
                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.OpCode == OpCodes.Ldsfld && instr.Operand is IField field &&
                        ReferenceEquals(field.DeclaringType, type) &&
                        field.FieldSig?.Type is SZArraySig arraySig)
                    {
                        var elemType = arraySig.Next?.ElementType;
                        if (elemType == ElementType.U1)
                            readsByteArrayField = true;
                        else if (elemType == ElementType.String)
                            readsStringArrayField = true;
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

                if (callsGetStream && wrapsBytes && readsByteArrayField && readsStringArrayField)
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

    private bool ShouldEncrypt(string resourceName, ResourceEncryptionSettings settings)
    {
        // Packed dependency payloads must stay plaintext for Assembly.Load, even if the user
        // overwrites excludePatterns and drops the default "Obfy.Embedded.*" entry.
        if (resourceName.StartsWith(DependencyEmbeddingObfuscator.ResourcePrefix, StringComparison.Ordinal))
            return false;

        // Check exclude patterns first (they take precedence)
        if (settings.ExcludePatterns.Any(p => MatchesPattern(resourceName, p)))
            return false;

        // Check include patterns
        return settings.IncludePatterns.Any(p => MatchesPattern(resourceName, p));
    }

    private static bool MatchesPattern(string name, string pattern) => WildcardMatcher.IsMatch(name, pattern);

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

        // Key field
        var keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        // Names of encrypted resources (the loader only decrypts a stream whose name is listed here)
        var namesField = new FieldDefUser(
            "_n",
            new FieldSig(new SZArraySig(module.CorLibTypes.String)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(namesField);

        // Algorithm-aware byte[] -> byte[] decryptor that inverts EncryptionHelper.EncryptBytes.
        var bytesDecrypt = algorithm == EncryptionAlgorithm.Aes256
            ? DecryptorIl.CreateAesDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateXorDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);

        var loadResource = CreateLoadResourceStreamMethod(module, typeDef, bytesDecrypt, keyField, namesField);
        typeDef.Methods.Add(loadResource);
        loadResource.Attributes = MethodAttributes.Assembly | MethodAttributes.Static;

        var loadTyped = CreateLoadResourceStreamTypedMethod(module, loadResource);
        typeDef.Methods.Add(loadTyped);

        var loadModule = CreateLoadResourceStreamModuleMethod(module, loadResource);
        typeDef.Methods.Add(loadModule);

        // Static constructor initializes the key and encrypted-resource-name table.
        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody { InitLocals = true };
        cctor.Body = cctorBody;
        DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, key);

        cctorBody.Instructions.Add(Instruction.CreateLdcI4(encryptedResourceNames.Count));
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.String.TypeDefOrRef));
        for (var i = 0; i < encryptedResourceNames.Count; i++)
        {
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Dup));
            cctorBody.Instructions.Add(Instruction.CreateLdcI4(i));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ldstr, encryptedResourceNames[i]));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }

        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stsfld, namesField));
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);

        context.ResourceDecryptorCctors[module] = cctor;
        RuntimeInjection.AddType(context, typeDef);

        if (RewriteResourceLoads(module, loadResource, loadTyped, loadModule, context) == 0)
        {
            context.Warnings.Add(
                "ResourceEncryption: resources were encrypted but no Assembly.GetManifestResourceStream(string) call sites were rewritten. Encrypted resources loaded any other way will be ciphertext.");
        }
    }

    /// <summary>
    /// Emits <c>static Stream LoadResourceStream(Assembly asm, string name)</c>. It fetches the
    /// manifest resource stream, and if <c>name</c> is one of the encrypted resources,
    /// decrypts the stream and returns it as a new MemoryStream; otherwise the original stream is
    /// returned unchanged so non-encrypted resources are never corrupted.
    /// </summary>
    private static MethodDef CreateLoadResourceStreamMethod(
        ModuleDef module,
        TypeDef decryptorType,
        MethodDef bytesDecrypt,
        FieldDef keyField,
        FieldDef namesField)
    {
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");
        var memoryStreamType = FrameworkReferences.Type(module, "System.IO", "MemoryStream");
        var assemblyType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var typeType = FrameworkReferences.Type(module, "System", "Type");
        var runtimeTypeHandleType = FrameworkReferences.Type(module, "System", "RuntimeTypeHandle");
        var stringType = module.CorLibTypes.String.ToTypeDefOrRef();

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
        body.Variables.Add(streamLocal);
        body.Variables.Add(bufferLocal);
        body.Variables.Add(resultLocal);
        body.Variables.Add(iLocal);

        var getStream = new MemberRefUser(module, "GetManifestResourceStream",
            MethodSig.CreateInstance(new ClassSig(streamType), module.CorLibTypes.String), assemblyType);
        var getTypeFromHandle = new MemberRefUser(module, "GetTypeFromHandle",
            MethodSig.CreateStatic(new ClassSig(typeType), new ValueTypeSig(runtimeTypeHandleType)), typeType);
        var getTypeAssembly = new MemberRefUser(module, "get_Assembly",
            MethodSig.CreateInstance(new ClassSig(assemblyType)), typeType);
        var stringEquality = new MemberRefUser(module, "op_Equality",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String, module.CorLibTypes.String),
            stringType);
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

        var checkEncryptedNames = Instruction.Create(OpCodes.Ldc_I4_0);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var loopBody = Instruction.Create(OpCodes.Ldsfld, namesField);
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

        // for (i = 0; i < _n.Length; i++) if (_n[i] == name) goto encrypted;
        body.Instructions.Add(checkEncryptedNames); // ldc.i4.0
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopBody); // ldsfld _n
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEquality));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, encrypted));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        body.Instructions.Add(loopCheck); // ldloc i
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, namesField));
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

        // try { buffer = new MemoryStream(); stream.CopyTo(buffer); result = new MemoryStream(D(buffer.ToArray(), _k)); }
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
