using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using dnlib.IO;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Default implementation of assembly processing using dnlib.
/// </summary>
public class AssemblyProcessor : IAssemblyProcessor
{
    private static readonly ConditionalWeakTable<ModuleDef, WebcilMetadata> WebcilMetadataByModule = new();

    private readonly ILogger<AssemblyProcessor> _logger;
    private readonly IReadOnlyList<IPePostProcessor> _postProcessors;

    public AssemblyProcessor(ILogger<AssemblyProcessor> logger, IEnumerable<IPePostProcessor>? postProcessors = null)
    {
        _logger = logger;
        var resolved = postProcessors is null ? null : postProcessors as ICollection<IPePostProcessor> ?? postProcessors.ToList();
        _postProcessors = (resolved is null || resolved.Count == 0
            ?
            [
                new MethodEncryptionPePostProcessor(),
                new AntiMetadataPePostProcessor(),
                new AntiTamperPePostProcessor()
            ]
            : resolved).OrderBy(p => p.Order).ToList();
    }

    /// <inheritdoc/>
    public async Task<PipelineContext> LoadAsync(string path, ObfySettings settings, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Loading assembly");
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = Path.GetFullPath(path);
        var moduleContext = ModuleDef.CreateModuleContext();
        // Load from an in-memory byte copy rather than the path directly: ModuleDefMD.Load(path)
        // memory-maps and locks the file for the module's lifetime, which blocks in-place output and
        // leaves the input locked if a later stage fails. Reading the bytes up front avoids the lock.
        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        WebcilMetadata? webcilMetadata = null;
        var isWasmExtension = Path.GetExtension(fullPath).Equals(".wasm", StringComparison.OrdinalIgnoreCase);
        if (WebcilContainer.IsWebcilWasm(bytes))
        {
            if (!WebcilContainer.TryUnwrap(bytes, out var peBytes, out webcilMetadata))
                throw new InvalidOperationException("File is a WebAssembly module but not a .NET Webcil container.");
            bytes = peBytes;
        }
        else if (isWasmExtension || WebcilContainer.HasWasmMagic(bytes))
        {
            throw new InvalidOperationException("File is a WebAssembly module but not a .NET Webcil container.");
        }

        byte[]? inputPdbBytes = null;
        var missingSiblingPdbWarning = false;
        if (settings.Metadata.EmitPrivatePdb && webcilMetadata is null)
        {
            var siblingPdb = Path.ChangeExtension(fullPath, ".pdb");
            if (File.Exists(siblingPdb))
            {
                inputPdbBytes = await File.ReadAllBytesAsync(siblingPdb, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                missingSiblingPdbWarning = true;
            }
        }

        var isReadyToRun = ReadyToRunInspector.IsReadyToRun(bytes);

        ModuleDefMD module;
        if (inputPdbBytes is not null)
        {
            var creationOptions = new ModuleCreationOptions(moduleContext)
            {
                TryToLoadPdbFromDisk = false,
                PdbFileOrData = inputPdbBytes
            };
            module = ModuleDefMD.Load(bytes, creationOptions);
        }
        else
        {
            module = ModuleDefMD.Load(bytes, moduleContext);
        }
        module.Location = fullPath;

        if (webcilMetadata is not null)
            WebcilMetadataByModule.AddOrUpdate(module, webcilMetadata);

        if (moduleContext.AssemblyResolver is AssemblyResolver resolver)
        {
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory) && !resolver.PostSearchPaths.Contains(directory))
                resolver.PostSearchPaths.Add(directory);
            AddModernRuntimeSearchPath(module, resolver);
            resolver.AddToCache(module);
        }

        _logger.LogDebug("Loaded assembly with {TypeCount} types", module.Types.Count);

        var context = PipelineContext.ForAssembly(module, settings);
        context.InputPath = path;
        context.WebcilMetadata = webcilMetadata;
        if (isReadyToRun)
        {
            const string r2rWarning =
                "Input assembly contains ReadyToRun (R2R) pre-compiled native images; stale R2R native headers " +
                "are stripped on save so CoreCLR executes the obfuscated IL rather than un-obfuscated native code. " +
                "Re-run crossgen2 after obfuscation if ReadyToRun startup images are required.";
            context.Warnings.Add(r2rWarning);
            _logger.LogWarning("{Warning}", r2rWarning);
        }
        if (missingSiblingPdbWarning)
        {
            context.Warnings.Add(
                $"Private PDB emission is enabled, but no sibling .pdb was found next to '{Path.GetFileName(fullPath)}'; skipping private PDB output.");
        }

        return context;
    }

    internal static void AddModernRuntimeSearchPath(ModuleDef module, AssemblyResolver resolver)
    {
        var runtimeDir = ResolveModernRuntimeSearchPath(
            module,
            typeof(object).Assembly.Location,
            Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        if (!string.IsNullOrEmpty(runtimeDir) && !resolver.PostSearchPaths.Contains(runtimeDir))
            resolver.PostSearchPaths.Add(runtimeDir);
    }

    internal static string? ResolveModernRuntimeSearchPath(
        ModuleDef module,
        string? runningObjectAssemblyLocation,
        string? dotnetRoot)
    {
        if (!FrameworkReferences.IsModernNet(module))
            return null;

        var targetVersion = FrameworkReferences.TryGetModernNetTargetVersion(module);
        var runningRuntimeDir = !string.IsNullOrEmpty(runningObjectAssemblyLocation)
            ? Path.GetDirectoryName(runningObjectAssemblyLocation)
            : null;

        var sharedRoots = new List<string>(2);
        if (!string.IsNullOrEmpty(runningRuntimeDir))
        {
            var parentDir = Path.GetDirectoryName(runningRuntimeDir);
            if (!string.IsNullOrEmpty(parentDir) &&
                string.Equals(Path.GetFileName(parentDir), "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(parentDir))
            {
                sharedRoots.Add(parentDir);
            }
        }

        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            var envSharedRoot = Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App");
            if (Directory.Exists(envSharedRoot) &&
                !sharedRoots.Any(r => string.Equals(r, envSharedRoot, StringComparison.OrdinalIgnoreCase)))
            {
                sharedRoots.Add(envSharedRoot);
            }
        }

        if (targetVersion is not null)
        {
            var matched = FindBestRuntimeDirectory(sharedRoots, targetVersion);
            if (matched is not null)
                return matched;
        }

        // Fall back to the running runtime directory when no matching major version is installed.
        if (!string.IsNullOrEmpty(runningRuntimeDir) && Directory.Exists(runningRuntimeDir))
            return runningRuntimeDir;

        return FindBestRuntimeDirectory(sharedRoots, targetVersion: null);
    }

    private static string? FindBestRuntimeDirectory(IReadOnlyList<string> sharedRoots, Version? targetVersion)
    {
        string? bestPath = null;
        Version? bestVersion = null;
        var bestMinorMatches = false;
        var bestIsPrerelease = true;

        foreach (var root in sharedRoots)
        {
            var pattern = targetVersion is not null ? $"{targetVersion.Major}.*" : "*";
            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.EnumerateDirectories(root, pattern);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var dir in candidates)
            {
                var dirName = Path.GetFileName(dir);
                if (!TryParseRuntimeFolderVersion(dirName, out var dirVersion, out var isPrerelease))
                    continue;
                if (targetVersion is not null && dirVersion.Major != targetVersion.Major)
                    continue;
                if (!File.Exists(Path.Combine(dir, "System.Private.CoreLib.dll")))
                    continue;

                var minorMatches = targetVersion is not null && dirVersion.Minor == targetVersion.Minor;
                var isBetter = bestVersion is null ||
                               (minorMatches && !bestMinorMatches) ||
                               (minorMatches == bestMinorMatches &&
                                (dirVersion > bestVersion ||
                                 (dirVersion == bestVersion && bestIsPrerelease && !isPrerelease)));
                if (isBetter)
                {
                    bestPath = dir;
                    bestVersion = dirVersion;
                    bestMinorMatches = minorMatches;
                    bestIsPrerelease = isPrerelease;
                }
            }
        }

        return bestPath;
    }

    private static bool TryParseRuntimeFolderVersion(string folderName, out Version version, out bool isPrerelease)
    {
        var dashIndex = folderName.IndexOf('-');
        isPrerelease = dashIndex >= 0;
        var core = isPrerelease ? folderName[..dashIndex] : folderName;
        return Version.TryParse(core, out version!);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The assembly is written to a temporary file in the target directory, post-processed and signed
    /// there, and only then moved over <paramref name="outputPath"/>. A failure at any step deletes the
    /// temporary file and leaves an existing target (including an in-place output that is also the
    /// input) exactly as it was.
    /// </remarks>
    public async Task SaveAsync(PipelineContext context, string outputPath, CancellationToken cancellationToken = default)
    {
        if (context.Module == null)
        {
            throw new InvalidOperationException("No module in context");
        }

        cancellationToken.ThrowIfCancellationRequested();
        _logger.LogDebug("Saving obfuscated assembly");

        var webcilMetadata = context.WebcilMetadata;
        if (webcilMetadata is null && WebcilMetadataByModule.TryGetValue(context.Module, out webcilMetadata))
            context.WebcilMetadata = webcilMetadata;

        var targetPath = Path.GetFullPath(outputPath);

        // Ensure output directory exists
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // StrongNameKey on the first write allocates the signature directory. After IL XOR,
        // AntiTamperPePostProcessor patches the integrity hash before AssemblySigner.SignInPlace
        // (zeroing both the hash slot and strong-name signature slot during hashing so signing
        // covers the patched hash).
        var strongNameKey = AssemblySigner.TryLoadKey(context.Settings.Signing);

        var metadataFlags = OutputMetadataFlags;
        if (context.Settings.Metadata.PruneUnusedMetadata ||
            context.MetadataPruned ||
            context.Settings.RuntimeProfile == RuntimeProfile.BlazorWasm ||
            webcilMetadata is not null)
        {
            // Compact definition tables (#~ without MethodPtr / #-) when metadata pruning deleted rows,
            // and for Blazor WebAssembly / Webcil outputs where Mono WASM mishandles MethodPtr indirection.
            metadataFlags &= ~PrunedDefinitionRidFlags;
        }
        else if (context.FieldMetadataPruned)
        {
            // Compact only the Field table when literal fields were stripped without pruning other definitions.
            metadataFlags &= ~MetadataFlags.PreserveFieldRids;
        }

        // Strip Obfy.Attributes.* declarative custom attributes before writing so protected binaries
        // carry zero Obfy markers and do not require Obfy.Attributes.dll at runtime.
        var strippedObfyAttrs = context.Settings.Metadata.StripObfyAttributes
            ? ObfyAttributeStripper.Strip(context.Module)
            : 0;
        if (strippedObfyAttrs > 0)
        {
            // Drop PreserveTypeRefRids so dnlib omits unreferenced Obfy.Attributes TypeRef + AssemblyRef rows.
            metadataFlags &= ~MetadataFlags.PreserveTypeRefRids;
            _logger.LogDebug("Stripped {Count} Obfy.Attributes custom attributes before write", strippedObfyAttrs);
        }

        var writerOptions = new ModuleWriterOptions(context.Module)
        {
            // Keep the row ids of the tables whose tokens reflection can see (see OutputMetadataFlags) unless
            // metadata pruning deleted rows, and let dnlib rebuild #Strings, #US and #Blob. PreserveAll also
            // copies the ORIGINAL heaps verbatim, which leaves every renamed name and encrypted literal readable.
            MetadataOptions = { Flags = metadataFlags },
            StrongNameKey = strongNameKey
        };

        if (context.Settings.Reproducible || !string.IsNullOrWhiteSpace(context.Settings.Seed))
        {
            context.Module.Mvid = ObfyRandom.NextGuid();
            writerOptions.PEHeadersOptions.TimeDateStamp = 0;
        }

        if (context.MethodEncryptionMetadata is not null)
        {
            // Keep per-method RVAs distinct so MethodBodyPeEncryptor never double-XORs pooled
            // identical IL bodies and each method receives its own nonce and ciphertext hash.
            writerOptions.ShareMethodBodies = false;
        }

        var emitPrivatePdb = context.Settings.Metadata.EmitPrivatePdb &&
                             webcilMetadata is null &&
                             context.Module.PdbState is not null;
        string? privatePdbPath = null;
        MemoryStream? privatePdbStream = null;
        if (emitPrivatePdb)
        {
            privatePdbPath = ResolvePrivatePdbPath(targetPath, context.Settings.Metadata.PrivatePdbDirectory);
            privatePdbStream = new MemoryStream();
            writerOptions.WritePdb = true;
            writerOptions.PdbStream = privatePdbStream;
            // Store only the filename (never a full local directory path) in the PE CodeView entry.
            writerOptions.PdbFileName = Path.GetFileName(privatePdbPath);
        }
        else if (context.Settings.Metadata.RemoveDebugInfo)
        {
            writerOptions.WritePdb = false;
        }

        if (context.Settings.Protection.AntiMetadataAnalysis &&
            webcilMetadata is null &&
            RuntimeProfileGating.AllowsPeMutation(context.Settings.RuntimeProfile))
        {
            foreach (var decoyHeap in CreateDecoyMetadataHeaps(context.Module))
                writerOptions.MetadataOptions.CustomHeaps.Add(decoyHeap);
        }

        var antiTamper = context.Settings.Protection.AntiTamper.Enabled;
        if (antiTamper && context.AntiTamperMetadata is null)
        {
            throw new InvalidOperationException("Anti-tamper is enabled but the runtime type was not injected.");
        }

        var targetExisted = File.Exists(targetPath);
        var tempPath = Path.Combine(
            directory ?? string.Empty,
            $"{Path.GetFileName(targetPath)}.obfy-{Guid.NewGuid():N}.tmp");

        try
        {
            // Control-flow (and other IL rewrites) can leave br.s / brfalse.s whose
            // targets no longer fit in a signed byte. dnlib then throws on write.
            foreach (var type in context.Module.GetTypes())
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;
                    method.Body.SimplifyBranches();
                    method.Body.OptimizeBranches();
                }
            }

            context.Module.Write(tempPath, writerOptions);
            foreach (var processor in _postProcessors)
                processor.Process(tempPath, context);
            if (strongNameKey is not null)
                AssemblySigner.SignInPlace(tempPath, strongNameKey);

            if (webcilMetadata is not null)
            {
                var peBytes = await File.ReadAllBytesAsync(tempPath, cancellationToken).ConfigureAwait(false);
                var wasmBytes = WebcilContainer.Wrap(peBytes, webcilMetadata);
                await File.WriteAllBytesAsync(tempPath, wasmBytes, cancellationToken).ConfigureAwait(false);
            }

            ReplaceTarget(tempPath, targetPath, targetExisted);

            if (privatePdbStream is not null && privatePdbPath is not null)
            {
                WritePrivatePdbAtomically(privatePdbStream.ToArray(), privatePdbPath);
                context.PrivatePdbPath = privatePdbPath;
                _logger.LogInformation("Private remapped Portable PDB written to {PdbPath}", privatePdbPath);
            }
        }
        catch (Exception ex) when (targetExisted && ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"{ex.Message} The existing output file was not modified.", ex);
        }
        finally
        {
            privatePdbStream?.Dispose();
            DeleteTempFile(tempPath);
        }

        if (context.Module is IDisposable disposable)
        {
            disposable.Dispose();
            context.Module = null;
        }

        _logger.LogDebug("Assembly saved successfully");
    }

    private static List<DataReaderHeap> CreateDecoyMetadataHeaps(ModuleDef module)
    {
        var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "#~", "#-", "#Strings", "#US", "#GUID", "#Blob", "#Pdb", "#Schema"
        };
        if (module is ModuleDefMD md && md.Metadata?.AllStreams is { } streams)
        {
            foreach (var stream in streams)
                forbidden.Add(stream.Name);
        }

        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var count = ObfyRandom.GetInt32(1, 4);
        var heaps = new List<DataReaderHeap>(count);
        Span<char> nameChars = stackalloc char[7];
        for (var h = 0; h < count; h++)
        {
            string streamName;
            do
            {
                nameChars[0] = '#';
                for (var i = 1; i < nameChars.Length; i++)
                    nameChars[i] = alphabet[ObfyRandom.GetInt32(alphabet.Length)];
                streamName = new string(nameChars);
            }
            while (!forbidden.Add(streamName));

            var size = ObfyRandom.GetInt32(8, 65) * 4;
            var payload = ObfyRandom.GetBytes(size);
            heaps.Add(new DataReaderHeap(streamName, ByteArrayDataReaderFactory.CreateReader(payload)));
        }

        return heaps;
    }

    /// <summary>
    /// The row ids of every table are preserved except MemberRef and MethodSpec; the string, user-string and blob
    /// heaps are not, so names and literals the pipeline removed or replaced are not carried into the output.
    /// <para>
    /// Preserving ids means the writer also emits, at each original id nothing claimed, the row it reads from the
    /// ORIGINAL metadata. A member reference whose signature mentions a generic parameter (<c>Box&lt;T&gt;.Item</c>
    /// used through <c>Box&lt;int&gt;</c>) is never claimed: dnlib hands every reader a fresh copy of it, so the
    /// renamer renames the copies the code uses and the writer adds the untouched originals next to them, still
    /// carrying their original names. Not preserving MemberRef ids drops those rows. A MethodSpec whose
    /// instantiation contains a generic parameter is a fresh copy as well. Preserving that id makes the writer
    /// emit the copy's member reference, and that reference still has the original name. MethodSpec rows hold no
    /// name themselves, but the member reference they point at does, so those ids are not preserved either.
    /// TypeSpec and StandAloneSig rows hold no name and do not point at one, so their ids stay. The tokens that
    /// survive are the ones token-based reflection can reach: TypeDef, Field, Method, Param, Event and Property
    /// (the members reflection hands out as <c>MetadataToken</c>, and what <c>Module.ResolveMethod(int)</c> and
    /// the like accept), plus TypeRef, TypeSpec and StandAloneSig, which only IL and signatures use.
    /// A MemberRef or MethodSpec token appears only in IL operands, where the writer writes the new row id
    /// itself; nothing in this tool keeps one as a number (the post-save steps find methods by full name and by
    /// RVA, the VM tables are indexes into helpers that load their members with <c>ldtoken</c>).
    /// </para>
    /// </summary>
    private const MetadataFlags PrunedDefinitionRidFlags =
        MetadataFlags.PreserveTypeDefRids
        | MetadataFlags.PreserveMethodRids
        | MetadataFlags.PreserveFieldRids
        | MetadataFlags.PreserveParamRids
        | MetadataFlags.PreserveEventRids
        | MetadataFlags.PreservePropertyRids;

    private const MetadataFlags OutputMetadataFlags =
        (MetadataFlags.PreserveRids
            & ~MetadataFlags.PreserveMemberRefRids
            & ~MetadataFlags.PreserveMethodSpecRids)
        | MetadataFlags.PreserveExtraSignatureData;

    private static string ResolvePrivatePdbPath(string targetPath, string? privatePdbDirectory)
    {
        var stem = Path.GetFileNameWithoutExtension(targetPath);
        if (!string.IsNullOrWhiteSpace(privatePdbDirectory))
            return Path.Combine(Path.GetFullPath(privatePdbDirectory.Trim()), stem + ".pdb");

        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? string.Empty;
        return Path.Combine(targetDir, stem + ".private.pdb");
    }

    private void WritePrivatePdbAtomically(byte[] pdbBytes, string destinationPath)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var existed = File.Exists(destinationPath);
        var tempPdb = Path.Combine(
            dir ?? string.Empty,
            $"{Path.GetFileName(destinationPath)}.obfy-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPdb, pdbBytes);
            ReplaceTarget(tempPdb, destinationPath, existed);
        }
        finally
        {
            DeleteTempFile(tempPdb);
        }
    }

    private static void ReplaceTarget(string tempPath, string targetPath, bool targetExisted)
    {
        if (targetExisted && OperatingSystem.IsWindows())
            File.Replace(tempPath, targetPath, destinationBackupFileName: null);
        else
            File.Move(tempPath, targetPath, overwrite: true);
    }

    private void DeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The exception text carries the path, so log its type only.
            _logger.LogWarning("Failed to delete a temporary output file ({ExceptionType})", ex.GetType().Name);
        }
    }
}
