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

                var encryptedBytes = EncryptionHelper.EncryptBytesSaltedXor(rawBytes, key);
                module.Resources.Add(new EmbeddedResource(resourceName, encryptedBytes));
                embedded++;
                stats.AssembliesEmbedded++;
            }

            if (embedded > 0)
                InjectResolver(module, context, key);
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

        var resolve = CreateResolveMethod(module, keyField, decryptMethod);
        typeDef.Methods.Add(resolve);

        var register = CreateRegisterMethod(module, resolve);
        typeDef.Methods.Add(register);

        RuntimeInjection.AppendHelperModuleInitializerCall(context, module, register);
    }

    private static MethodDef CreateRegisterMethod(ModuleDef module, MethodDef resolve)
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
        var body = new CilBody();
        method.Body = body;
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getDomain));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldftn, resolve));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, handlerCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, addResolve));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateResolveMethod(ModuleDef module, FieldDef keyField, MethodDef decryptMethod)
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
        var load = new MemberRefUser(module, "Load",
            MethodSig.CreateStatic(new ClassSig(assemblyType), new SZArraySig(module.CorLibTypes.Byte)),
            assemblyType);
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
        body.Instructions.Add(Instruction.Create(OpCodes.Call, load));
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
