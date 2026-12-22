using System.Buffers.Binary;
using System.IO.Compression;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Embeds sibling <c>{AssemblyRef.Name}.dll</c> files next to the input as
/// <c>Obfy.Embedded.{name}.dll</c> resources and loads them via
/// <c>AppDomain.CurrentDomain.AssemblyResolve</c>. Disabled on NativeAOT / Unity IL2CPP / Blazor WASM.
/// Does not probe NuGet, GAC, or <c>.exe</c> files, and does not strip assembly references.
/// </summary>
public class DependencyEmbeddingObfuscator : IObfuscator
{
    public const string ResourcePrefix = "Obfy.Embedded.";

    private readonly ILogger<DependencyEmbeddingObfuscator> _logger;

    public DependencyEmbeddingObfuscator(ILogger<DependencyEmbeddingObfuscator> logger)
    {
        _logger = logger;
    }

    public string Name => "DependencyEmbedding";

    public int Priority => (int)ObfuscationPhase.DependencyEmbedding;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) =>
        settings.DependencyEmbedding.Enabled &&
        !RuntimeProfileGating.BlocksAssemblyResolve(settings.RuntimeProfile);

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var stats = new ObfuscationStatistics();
        var settings = context.Settings.DependencyEmbedding;

        try
        {
            var inputPath = context.InputPath;
            if (string.IsNullOrWhiteSpace(inputPath))
            {
                const string missingPath =
                    "Dependency embedding was enabled but the input path is missing; no assemblies were packed.";
                context.Warnings.Add(missingPath);
                _logger.LogWarning("{Warning}", missingPath);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            inputPath = Path.GetFullPath(inputPath);
            var inputDir = Path.GetDirectoryName(inputPath);
            if (string.IsNullOrEmpty(inputDir) || !Directory.Exists(inputDir))
            {
                var warning =
                    "Dependency embedding was enabled but the input directory is missing; no assemblies were packed.";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            var selfName = string.IsNullOrWhiteSpace(module.Assembly?.Name?.String)
                ? Path.GetFileNameWithoutExtension(inputPath)
                : module.Assembly.Name.String;
            var searchDirs = BuildSearchDirectories(inputDir, context.DependencySearchDirectories);
            var key = EncryptionHelper.GenerateKey(EncryptionAlgorithm.Xor);
            var embeddedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var embedded = 0;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(selfName))
                visited.Add(selfName);
            var inputFileStem = Path.GetFileNameWithoutExtension(inputPath);
            if (!string.IsNullOrWhiteSpace(inputFileStem))
                visited.Add(inputFileStem);

            var queue = new Queue<string>();
            EnqueueAssemblyRefs(module, visited, queue);

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var simple = queue.Dequeue();

                if (IsFrameworkAssembly(simple))
                    continue;

                // The name comes from the (untrusted) input assembly: only a plain file name that resolves
                // to a file directly inside a searched folder may be embedded.
                var fileName = simple + ".dll";
                if (!TryResolveSibling(inputDir, simple, fileName, out _))
                {
                    context.Warnings.Add(
                        "Dependency embedding: an assembly reference name is not a plain file name and was not packed.");
                    continue;
                }

                if (!IsIncluded(fileName, settings))
                    continue;

                var path = FindSiblingInDirectories(searchDirs, simple, fileName);
                if (path is null)
                {
                    context.Warnings.Add(
                        $"Dependency embedding: referenced assembly '{fileName}' was not found next to the input and was not packed.");
                    continue;
                }

                var resourceName = ResourcePrefix + simple + ".dll";
                if (module.Resources.Any(r => r.Name == resourceName))
                {
                    context.Warnings.Add(
                        $"Dependency embedding: resource '{resourceName}' already exists; not replaced.");
                    continue;
                }

                var rawBytes = File.ReadAllBytes(path);
                EnqueueTransitiveRefs(rawBytes, visited, queue);

                var encryptedBytes = EncodeEmbeddedPayload(rawBytes, key);
                module.Resources.Add(new EmbeddedResource(resourceName, encryptedBytes));
                embeddedMap[simple] = resourceName;
                embedded++;
                stats.AssembliesEmbedded++;
            }

            if (embedded > 0)
            {
                context.EmbeddedDependencies = new EmbeddedDependencyManifest(key, embeddedMap);
                InjectResolver(module, context, key);
            }
            else
            {
                const string unused =
                    "Dependency embedding was enabled but no referenced assemblies were packed. " +
                    "Refs must be '{Name}.dll' next to the input; framework assemblies are not embedded.";
                context.Warnings.Add(unused);
                _logger.LogWarning("{Warning}", unused);
            }

            _logger.LogInformation("Embedded {Count} dependency assemblies", embedded);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Dependency embedding failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Dependency embedding failed: {ex.Message}", ex));
        }
    }

    private static List<string> BuildSearchDirectories(string inputDir, IEnumerable<string> additionalDirs)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var result = new List<string>();

        void TryAdd(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (Directory.Exists(full) && seen.Add(full))
                result.Add(full);
        }

        TryAdd(inputDir);
        foreach (var extra in additionalDirs)
            TryAdd(extra);

        return result;
    }

    private static string? FindSiblingInDirectories(List<string> searchDirs, string simpleName, string fileName)
    {
        foreach (var dir in searchDirs)
        {
            if (TryResolveSibling(dir, simpleName, fileName, out var candidate) && File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// Resolves <paramref name="fileName"/> next to the input. Rejects a name with a directory part (separators,
    /// a root, a drive or stream colon, wildcard or other invalid file-name characters) and re-checks that
    /// the full path sits directly inside <paramref name="inputDir"/>, so a name like <c>..\x</c> cannot
    /// climb out of it.
    /// </summary>
    internal static bool TryResolveSibling(string inputDir, string simpleName, string fileName, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(simpleName) ||
            string.IsNullOrWhiteSpace(fileName) ||
            ContainsInvalidFileNameChar(simpleName) ||
            ContainsInvalidFileNameChar(fileName) ||
            Path.IsPathRooted(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return false;
        }

        var full = Path.GetFullPath(Path.Combine(inputDir, fileName));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var directory = Path.GetDirectoryName(full);
        if (directory is null ||
            !string.Equals(
                Path.TrimEndingDirectorySeparator(directory),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputDir)),
                comparison))
        {
            return false;
        }

        path = full;
        return true;
    }

    private static bool ContainsInvalidFileNameChar(string name)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return true;

        foreach (var ch in name)
        {
            // Enforce Windows-strict invalid file-name characters across Linux/macOS too,
            // where Path.GetInvalidFileNameChars() only contains '\0' and '/'.
            if (ch < 0x20 || ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return true;
        }

        return false;
    }

    private static bool IsIncluded(string fileName, DependencyEmbeddingSettings settings)
    {
        var excludes = settings.ExcludePatterns ?? new List<string>();
        var includes = settings.IncludePatterns ?? new List<string>();
        if (excludes.Any(p => WildcardMatcher.IsMatch(fileName, p)))
            return false;
        return includes.Count == 0 ||
               includes.Any(p => WildcardMatcher.IsMatch(fileName, p));
    }

    internal static bool IsFrameworkAssembly(string simpleName) =>
        simpleName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
        simpleName.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
        simpleName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
        simpleName.Equals("WindowsBase", StringComparison.OrdinalIgnoreCase) ||
        simpleName.Equals("PresentationCore", StringComparison.OrdinalIgnoreCase) ||
        simpleName.Equals("PresentationFramework", StringComparison.OrdinalIgnoreCase) ||
        simpleName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        simpleName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        simpleName.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase);

    private static void EnqueueAssemblyRefs(ModuleDef sourceModule, HashSet<string> visited, Queue<string> queue)
    {
        foreach (var asmRef in sourceModule.GetAssemblyRefs())
        {
            var simple = asmRef.Name?.String;
            if (!string.IsNullOrEmpty(simple) && visited.Add(simple))
                queue.Enqueue(simple);
        }
    }

    private static void EnqueueTransitiveRefs(byte[] assemblyBytes, HashSet<string> visited, Queue<string> queue)
    {
        try
        {
            using var depModule = ModuleDefMD.Load(assemblyBytes);
            EnqueueAssemblyRefs(depModule, visited, queue);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidDataException)
        {
            // Non-PE or synthetic test payloads still embed cleanly without transitive refs.
        }
    }

    /// <summary>
    /// Compresses and encrypts raw dependency bytes in the exact wire format decoded by the
    /// injected <c>&lt;Embed&gt;</c> resolver.
    /// </summary>
    internal static byte[] EncodeEmbeddedPayload(byte[] rawAssemblyBytes, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(rawAssemblyBytes);
        ArgumentNullException.ThrowIfNull(key);
        var compressedPayload = CompressWithLengthHeader(rawAssemblyBytes);
        return EncryptionHelper.EncryptBytesSaltedXor(compressedPayload, key);
    }

    private static byte[] CompressWithLengthHeader(byte[] rawBytes)
    {
        using var ms = new MemoryStream();
        Span<byte> lengthHeader = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthHeader, rawBytes.Length);
        ms.Write(lengthHeader);
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(rawBytes, 0, rawBytes.Length);
        }

        return ms.ToArray();
    }

    private static void InjectResolver(ModuleDef module, PipelineContext context, byte[] key)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<Embed>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };
        RuntimeInjection.AddType(context, typeDef);

        var keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody { InitLocals = true };
        cctor.Body = cctorBody;
        DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, key);
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);

        var decryptMethod = DecryptorIl.CreateSaltedXorDecryptBytes(
            module, "D", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(decryptMethod);

        var inflateMethod = CreateInflateMethod(module);
        typeDef.Methods.Add(inflateMethod);

        var loadAssemblyMethod = CreateLoadAssemblyMethod(module, typeDef);
        typeDef.Methods.Add(loadAssemblyMethod);

        var resolve = CreateResolveMethod(module, keyField, decryptMethod, inflateMethod, loadAssemblyMethod);
        typeDef.Methods.Add(resolve);

        MethodDef? onResolving = null;
        MethodDef? onUnloading = null;
        if (FrameworkReferences.IsModernNet(module))
        {
            onResolving = CreateOnResolvingMethod(module, resolve);
            typeDef.Methods.Add(onResolving);
            onUnloading = CreateOnUnloadingMethod(module, onResolving);
            typeDef.Methods.Add(onUnloading);
        }

        var register = CreateRegisterMethod(module, typeDef, resolve, onResolving, onUnloading);
        typeDef.Methods.Add(register);

        RuntimeInjection.AppendHelperModuleInitializerCall(context, module, register);
    }

    private static MethodDef CreateInflateMethod(ModuleDef module)
    {
        var argExType = FrameworkReferences.Type(module, "System", "ArgumentException");
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");
        var msType = FrameworkReferences.Type(module, "System.IO", "MemoryStream");
        var deflateType = FrameworkReferences.Type(module, "System.IO.Compression", "DeflateStream");
        var compressionModeType = FrameworkReferences.Type(module, "System.IO.Compression", "CompressionMode");

        var argExCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), argExType);
        var msCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(
                module.CorLibTypes.Void,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            msType);
        var deflateCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(
                module.CorLibTypes.Void,
                new ClassSig(streamType),
                new ValueTypeSig(compressionModeType)),
            deflateType);
        var deflateRead = new MemberRefUser(module, "Read",
            MethodSig.CreateInstance(
                module.CorLibTypes.Int32,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            deflateType);
        var streamDispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void), streamType);

        var method = new MethodDefUser(
            "Inflate",
            MethodSig.CreateStatic(
                new SZArraySig(module.CorLibTypes.Byte),
                new SZArraySig(module.CorLibTypes.Byte)),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var uncompressedLenLocal = new Local(module.CorLibTypes.Int32);
        var outputLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var msLocal = new Local(new ClassSig(msType));
        var dsLocal = new Local(new ClassSig(deflateType));
        var totalReadLocal = new Local(module.CorLibTypes.Int32);
        var nLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(uncompressedLenLocal);
        body.Variables.Add(outputLocal);
        body.Variables.Add(msLocal);
        body.Variables.Add(dsLocal);
        body.Variables.Add(totalReadLocal);
        body.Variables.Add(nLocal);

        var throwInvalid = Instruction.Create(OpCodes.Ldstr, "Invalid compressed dependency payload.");
        var validHeader = Instruction.Create(OpCodes.Ldarg_0);
        var checkZero = Instruction.Create(OpCodes.Ldloc, uncompressedLenLocal);
        var allocOutput = Instruction.Create(OpCodes.Ldloc, uncompressedLenLocal);
        var tryStart = Instruction.Create(OpCodes.Ldarg_0);
        var loopBody = Instruction.Create(OpCodes.Ldloc, dsLocal);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, totalReadLocal);
        var loopDone = Instruction.Create(OpCodes.Ldloc, totalReadLocal);
        var finallyStart = Instruction.Create(OpCodes.Ldloc, dsLocal);
        var checkMs = Instruction.Create(OpCodes.Ldloc, msLocal);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var afterTry = Instruction.Create(OpCodes.Ldloc, outputLocal);
        var leaveTry = Instruction.Create(OpCodes.Leave, afterTry);

        // if (payload == null || payload.Length < 4) throw ArgumentException
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, throwInvalid));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(4));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, validHeader));

        body.Instructions.Add(throwInvalid);
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, argExCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        // uncompressedLen = payload[0] | (payload[1] << 8) | (payload[2] << 16) | (payload[3] << 24)
        body.Instructions.Add(validHeader);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        for (var shift = 8; shift <= 24; shift += 8)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.CreateLdcI4(shift / 8));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
            body.Instructions.Add(Instruction.CreateLdcI4(shift));
            body.Instructions.Add(Instruction.Create(OpCodes.Shl));
            body.Instructions.Add(Instruction.Create(OpCodes.Or));
        }
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, uncompressedLenLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, uncompressedLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, throwInvalid));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, uncompressedLenLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(512 * 1024 * 1024));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, throwInvalid));

        body.Instructions.Add(checkZero);
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, allocOutput));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // output = new byte[uncompressedLen]
        body.Instructions.Add(allocOutput);
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, outputLocal));

        // try { ms = new MemoryStream(payload, 4, payload.Length - 4); ds = new DeflateStream(ms, CompressionMode.Decompress); ... }
        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.CreateLdcI4(4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.CreateLdcI4(4));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, msCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, msLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, msLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0)); // CompressionMode.Decompress == 0
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, deflateCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, dsLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, totalReadLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, outputLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, totalReadLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, uncompressedLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, totalReadLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, deflateRead));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, loopDone));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, totalReadLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, totalReadLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, uncompressedLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        body.Instructions.Add(loopDone);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, uncompressedLenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveTry));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Truncated compressed dependency payload."));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, argExCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));
        body.Instructions.Add(leaveTry);

        // finally { ds?.Dispose(); ms?.Dispose(); }
        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, checkMs));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, dsLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, streamDispose));

        body.Instructions.Add(checkMs);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, endFinally));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, msLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, streamDispose));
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

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateLoadAssemblyMethod(ModuleDef module, TypeDef embedType)
    {
        var asmType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var asmLoad = new MemberRefUser(module, "Load",
            MethodSig.CreateStatic(new ClassSig(asmType), new SZArraySig(module.CorLibTypes.Byte)),
            asmType);

        var method = new MethodDefUser(
            "LoadAssembly",
            MethodSig.CreateStatic(new ClassSig(asmType), new SZArraySig(module.CorLibTypes.Byte)),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        if (!FrameworkReferences.IsModernNet(module))
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, asmLoad));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            body.UpdateInstructionOffsets();
            return method;
        }

        var typeType = FrameworkReferences.Type(module, "System", "Type");
        var runtimeTypeHandleType = FrameworkReferences.Type(module, "System", "RuntimeTypeHandle");
        var alcType = FrameworkReferences.Type(module, "System.Runtime.Loader", "AssemblyLoadContext");
        var msType = FrameworkReferences.Type(module, "System.IO", "MemoryStream");
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");

        var getTypeFromHandle = new MemberRefUser(module, "GetTypeFromHandle",
            MethodSig.CreateStatic(new ClassSig(typeType), new ValueTypeSig(runtimeTypeHandleType)),
            typeType);
        var getTypeAssembly = new MemberRefUser(module, "get_Assembly",
            MethodSig.CreateInstance(new ClassSig(asmType)),
            typeType);
        var getLoadContext = new MemberRefUser(module, "GetLoadContext",
            MethodSig.CreateStatic(new ClassSig(alcType), new ClassSig(asmType)),
            alcType);
        var msCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(module.CorLibTypes.Byte)),
            msType);
        var loadFromStream = new MemberRefUser(module, "LoadFromStream",
            MethodSig.CreateInstance(new ClassSig(asmType), new ClassSig(streamType)),
            alcType);
        var streamDispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            streamType);

        var alcLocal = new Local(new ClassSig(alcType));
        var msLocal = new Local(new ClassSig(msType));
        var resultLocal = new Local(new ClassSig(asmType));
        body.Variables.Add(alcLocal);
        body.Variables.Add(msLocal);
        body.Variables.Add(resultLocal);

        var tryStart = Instruction.Create(OpCodes.Ldarg_0);
        var finallyStart = Instruction.Create(OpCodes.Ldloc, msLocal);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var afterTry = Instruction.Create(OpCodes.Ldloc, resultLocal);

        // var alc = AssemblyLoadContext.GetLoadContext(typeof(<Embed>).Assembly);
        // if (alc == null) return Assembly.Load(pe);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, embedType));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getTypeFromHandle));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getTypeAssembly));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getLoadContext));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, alcLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, alcLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, tryStart));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, asmLoad));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // try { ms = new MemoryStream(pe); result = alc.LoadFromStream(ms); }
        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, msCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, msLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, alcLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, msLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, loadFromStream));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

        // finally { ms?.Dispose(); }
        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, endFinally));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, msLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, streamDispose));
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

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateOnResolvingMethod(ModuleDef module, MethodDef resolve)
    {
        var alcType = FrameworkReferences.Type(module, "System.Runtime.Loader", "AssemblyLoadContext");
        var asmNameType = FrameworkReferences.Type(module, "System.Reflection", "AssemblyName");
        var asmType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var argsType = FrameworkReferences.Type(module, "System", "ResolveEventArgs");
        var stringType = FrameworkReferences.Type(module, "System", "String");

        var getFullName = new MemberRefUser(module, "get_FullName",
            MethodSig.CreateInstance(module.CorLibTypes.String), asmNameType);
        var isNullOrEmpty = new MemberRefUser(module, "IsNullOrEmpty",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String), stringType);
        var argsCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), argsType);

        var method = new MethodDefUser(
            "OnResolving",
            MethodSig.CreateStatic(
                new ClassSig(asmType),
                new ClassSig(alcType),
                new ClassSig(asmNameType)),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var fullNameLocal = new Local(module.CorLibTypes.String);
        body.Variables.Add(fullNameLocal);

        var hasName = Instruction.Create(OpCodes.Ldarg_1);
        var callResolve = Instruction.Create(OpCodes.Ldnull);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, hasName));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(hasName);
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getFullName));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, fullNameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, fullNameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isNullOrEmpty));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, callResolve));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(callResolve);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, fullNameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, argsCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, resolve));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static (TypeRefUser AlcType, TypeSig Func3Sig, MemberRefUser Func3Ctor, TypeSig Action1Sig, MemberRefUser Action1Ctor)
        CreateAlcEventTypes(ModuleDef module)
    {
        var alcType = FrameworkReferences.Type(module, "System.Runtime.Loader", "AssemblyLoadContext");
        var asmNameType = FrameworkReferences.Type(module, "System.Reflection", "AssemblyName");
        var asmType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var func3Type = FrameworkReferences.Type(module, "System", "Func`3");
        var action1Type = FrameworkReferences.Type(module, "System", "Action`1");

        var func3InstSig = new GenericInstSig(
            new ClassSig(func3Type),
            new ClassSig(alcType),
            new ClassSig(asmNameType),
            new ClassSig(asmType));
        var func3Ctor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Object, module.CorLibTypes.IntPtr),
            new TypeSpecUser(func3InstSig));

        var action1InstSig = new GenericInstSig(new ClassSig(action1Type), new ClassSig(alcType));
        var action1Ctor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Object, module.CorLibTypes.IntPtr),
            new TypeSpecUser(action1InstSig));

        return (alcType, func3InstSig, func3Ctor, action1InstSig, action1Ctor);
    }

    private static void EmitAlcEventAccessor(
        CilBody body,
        ModuleDef module,
        TypeRefUser alcType,
        string accessorName,
        TypeSig delegateSig,
        MemberRefUser delegateCtor,
        MethodDef targetMethod)
    {
        var accessor = new MemberRefUser(module, accessorName,
            MethodSig.CreateInstance(module.CorLibTypes.Void, delegateSig),
            alcType);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldftn, targetMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, delegateCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, accessor));
    }

    private static MethodDef CreateOnUnloadingMethod(ModuleDef module, MethodDef onResolving)
    {
        var (alcType, func3Sig, func3Ctor, action1Sig, action1Ctor) = CreateAlcEventTypes(module);

        var method = new MethodDefUser(
            "OnUnloading",
            MethodSig.CreateStatic(module.CorLibTypes.Void, new ClassSig(alcType)),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var detach = Instruction.Create(OpCodes.Ldarg_0);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, detach));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(detach);
        EmitAlcEventAccessor(body, module, alcType, "remove_Resolving", func3Sig, func3Ctor, onResolving);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        EmitAlcEventAccessor(body, module, alcType, "remove_Unloading", action1Sig, action1Ctor, method);

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateRegisterMethod(
        ModuleDef module,
        TypeDef embedType,
        MethodDef resolve,
        MethodDef? onResolving,
        MethodDef? onUnloading)
    {
        var domain = FrameworkReferences.Type(module, "System", "AppDomain");
        var handler = FrameworkReferences.Type(module, "System", "ResolveEventHandler");
        var getDomain = new MemberRefUser(module, "get_CurrentDomain",
            MethodSig.CreateStatic(new ClassSig(domain)), domain);
        var handlerCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Object, module.CorLibTypes.IntPtr),
            handler);
        var addResolve = new MemberRefUser(module, "add_AssemblyResolve",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new ClassSig(handler)), domain);

        var method = new MethodDefUser(
            "Register",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        if (onResolving is not null && onUnloading is not null)
        {
            var typeType = FrameworkReferences.Type(module, "System", "Type");
            var runtimeTypeHandleType = FrameworkReferences.Type(module, "System", "RuntimeTypeHandle");
            var asmType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
            var (alcType, func3Sig, func3Ctor, action1Sig, action1Ctor) = CreateAlcEventTypes(module);

            var getTypeFromHandle = new MemberRefUser(module, "GetTypeFromHandle",
                MethodSig.CreateStatic(new ClassSig(typeType), new ValueTypeSig(runtimeTypeHandleType)),
                typeType);
            var getTypeAssembly = new MemberRefUser(module, "get_Assembly",
                MethodSig.CreateInstance(new ClassSig(asmType)),
                typeType);
            var getLoadContext = new MemberRefUser(module, "GetLoadContext",
                MethodSig.CreateStatic(new ClassSig(alcType), new ClassSig(asmType)),
                alcType);

            var alcLocal = new Local(new ClassSig(alcType));
            body.Variables.Add(alcLocal);

            var fallback = Instruction.Create(OpCodes.Call, getDomain);

            body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, embedType));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getTypeFromHandle));
            body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getTypeAssembly));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getLoadContext));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, alcLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, alcLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, fallback));

            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, alcLocal));
            EmitAlcEventAccessor(body, module, alcType, "add_Resolving", func3Sig, func3Ctor, onResolving);

            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, alcLocal));
            EmitAlcEventAccessor(body, module, alcType, "add_Unloading", action1Sig, action1Ctor, onUnloading);

            body.Instructions.Add(Instruction.Create(OpCodes.Ret));

            body.Instructions.Add(fallback);
        }
        else
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getDomain));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldftn, resolve));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, handlerCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, addResolve));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateResolveMethod(
        ModuleDef module,
        FieldDef keyField,
        MethodDef decryptMethod,
        MethodDef inflateMethod,
        MethodDef loadAssemblyMethod)
    {
        var assemblyType = FrameworkReferences.Type(module, "System.Reflection", "Assembly");
        var assemblyNameType = FrameworkReferences.Type(module, "System.Reflection", "AssemblyName");
        var streamType = FrameworkReferences.Type(module, "System.IO", "Stream");
        var argsType = FrameworkReferences.Type(module, "System", "ResolveEventArgs");
        var exceptionType = FrameworkReferences.Type(module, "System", "Exception");
        var stringType = FrameworkReferences.Type(module, "System", "String");

        var method = new MethodDefUser(
            "Resolve",
            MethodSig.CreateStatic(
                new ClassSig(assemblyType),
                module.CorLibTypes.Object,
                new ClassSig(argsType)),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var nameLocal = new Local(module.CorLibTypes.String);
        var streamLocal = new Local(new ClassSig(streamType));
        var bufLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var offsetLocal = new Local(module.CorLibTypes.Int32);
        var nLocal = new Local(module.CorLibTypes.Int32);
        var resultLocal = new Local(new ClassSig(assemblyType));
        body.Variables.Add(nameLocal);
        body.Variables.Add(streamLocal);
        body.Variables.Add(bufLocal);
        body.Variables.Add(offsetLocal);
        body.Variables.Add(nLocal);
        body.Variables.Add(resultLocal);

        var getArgsName = new MemberRefUser(module, "get_Name",
            MethodSig.CreateInstance(module.CorLibTypes.String), argsType);
        var asmNameCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), assemblyNameType);
        var getAsmName = new MemberRefUser(module, "get_Name",
            MethodSig.CreateInstance(module.CorLibTypes.String), assemblyNameType);
        var isNullOrEmpty = new MemberRefUser(module, "IsNullOrEmpty",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String), stringType);
        var getExecuting = new MemberRefUser(module, "GetExecutingAssembly",
            MethodSig.CreateStatic(new ClassSig(assemblyType)), assemblyType);
        var getStream = new MemberRefUser(module, "GetManifestResourceStream",
            MethodSig.CreateInstance(new ClassSig(streamType), module.CorLibTypes.String), assemblyType);
        var concat3 = new MemberRefUser(module, "Concat",
            MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.String, module.CorLibTypes.String, module.CorLibTypes.String),
            stringType);
        var getLength = new MemberRefUser(module, "get_Length",
            MethodSig.CreateInstance(module.CorLibTypes.Int64), streamType);
        var read = new MemberRefUser(module, "Read",
            MethodSig.CreateInstance(module.CorLibTypes.Int32, new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32, module.CorLibTypes.Int32), streamType);
        var dispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void), streamType);

        var tryNameStart = Instruction.Create(OpCodes.Ldarg_1);
        var nameCatchStart = Instruction.Create(OpCodes.Pop);
        var afterNameTry = Instruction.Create(OpCodes.Ldloc, nameLocal);
        var tryStreamStart = Instruction.Create(OpCodes.Ldloc, streamLocal);
        var readLoop = Instruction.Create(OpCodes.Ldloc, offsetLocal);
        var doneRead = Instruction.Create(OpCodes.Ldloc, offsetLocal);
        var afterStreamTry = Instruction.Create(OpCodes.Ldloc, resultLocal);
        var leaveStreamTry = Instruction.Create(OpCodes.Leave, afterStreamTry);
        var finallyStart = Instruction.Create(OpCodes.Ldloc, streamLocal);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var retNull = Instruction.Create(OpCodes.Ldnull);

        // if (args == null) return null;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, tryNameStart));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // try { nameLocal = new AssemblyName(args.Name).Name; } catch (Exception) { return null; }
        body.Instructions.Add(tryNameStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getArgsName));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, asmNameCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getAsmName));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterNameTry));

        body.Instructions.Add(nameCatchStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retNull));

        // if (string.IsNullOrEmpty(nameLocal)) return null;
        body.Instructions.Add(afterNameTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isNullOrEmpty));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, retNull));

        // streamLocal = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourcePrefix + nameLocal + ".dll");
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getExecuting));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, ResourcePrefix));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nameLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, ".dll"));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, concat3));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getStream));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, retNull));

        // resultLocal = null; try { ... read stream ... resultLocal = Assembly.Load(bufLocal); }
        // finally { streamLocal?.Dispose(); }
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

        body.Instructions.Add(tryStreamStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_Ovf_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bufLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));

        body.Instructions.Add(readLoop);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, doneRead));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, read));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, doneRead));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, offsetLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, readLoop));

        body.Instructions.Add(doneRead);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, leaveStreamTry));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, decryptMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, inflateMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, loadAssemblyMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
        body.Instructions.Add(leaveStreamTry);

        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, endFinally));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, streamLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));
        body.Instructions.Add(endFinally);

        body.Instructions.Add(afterStreamTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(retNull);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryNameStart,
            TryEnd = nameCatchStart,
            HandlerStart = nameCatchStart,
            HandlerEnd = afterNameTry,
            CatchType = exceptionType
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStreamStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = afterStreamTry
        });

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }
}
