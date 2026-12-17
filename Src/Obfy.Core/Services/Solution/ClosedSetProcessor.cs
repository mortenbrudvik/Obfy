using dnlib.DotNet;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services.Solution;

/// <summary>
/// Default closed-set coordinator: one module context, one rename pass, per-module pipeline,
/// all-or-nothing write. A member that fails to load fails the run before renaming, so the
/// rest of the set is not rewritten against an incomplete assembly list.
/// Settings follow the single-file rules: cloned, a non-Custom level is applied, then validated. The log
/// carries counts, module numbers and exception types, never paths or exception text.
/// </summary>
public class ClosedSetProcessor : IClosedSetProcessor
{
    private readonly ILogger<ClosedSetProcessor> _logger;
    private readonly IObfuscationPipeline _pipeline;
    private readonly IAssemblyProcessor _assemblyProcessor;
    private readonly SymbolRenamingObfuscator _renamer;

    public ClosedSetProcessor(
        ILogger<ClosedSetProcessor> logger,
        IObfuscationPipeline pipeline,
        IAssemblyProcessor assemblyProcessor,
        SymbolRenamingObfuscator renamer)
    {
        _logger = logger;
        _pipeline = pipeline;
        _assemblyProcessor = assemblyProcessor;
        _renamer = renamer;
    }

    /// <inheritdoc/>
    public async Task<ClosedSetResult> ExecuteAsync(
        IReadOnlyList<ClosedSetInput> inputs,
        string outputDirectory,
        ObfySettings baseSettings,
        bool forcePreservePublic = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(baseSettings);

        // Same rules as ObfuscationService.ObfuscateAsync: a copy (the caller's object is never mutated), the
        // level applied unless the caller passed Custom (the CLI and UI do, so explicit flags win), then validated.
        // A failure is a result, not an exception.
        if (!SettingsPreparer.TryCloneAndValidate(
                baseSettings, _logger, out var validatedSettings, out var errorMessage, out _))
        {
            return ClosedSetResult.Failed(errorMessage!);
        }

        baseSettings = validatedSettings!;

        string? tempDir = null;
        var loaded = new List<LoadedModule>();
        var loadFailures = new List<ClosedSetLoadFailure>();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await LoadRemainingAsync(inputs, loaded, loadFailures, cancellationToken).ConfigureAwait(false);

            if (loaded.Count == 0)
            {
                return ClosedSetResult.Failed("No assemblies could be loaded.", loadFailures);
            }

            if (loadFailures.Count > 0)
            {
                return ClosedSetResult.Failed(
                    $"Closed-set obfuscation stopped because {loadFailures.Count} assembly(ies) failed to load.",
                    loadFailures);
            }

            var protectedMembers = loaded
                .Where(m => ProtectedInputGuard.ContainsInjectedHelpers(m.Module))
                .Select(m => Path.GetFileName(m.Input.AssemblyPath))
                .ToList();
            if (protectedMembers.Count > 0)
            {
                _logger.LogWarning(
                    "{Count} closed-set member(s) already contain Obfy runtime helper types or structural protection markers; run refused",
                    protectedMembers.Count);
                return ClosedSetResult.Failed(
                    $"Closed-set obfuscation stopped: {string.Join(", ", protectedMembers)} "
                    + (protectedMembers.Count == 1 ? "is" : "are")
                    + " already protected (Obfy runtime helper types or structural protection markers are present). Running Obfy on its own output "
                    + "would inject them twice and can corrupt the result. Protect the original builds instead.",
                    loadFailures);
            }

            var hasEntryPoint = loaded.Any(static m => HasEntryPoint(m.Module));
            var referencedByExe = FindAssembliesReferencedByEntryPoints(loaded);

            var jobs = new List<ModuleJob>(loaded.Count);
            var relativeOutputs = AssignRelativeOutputPaths(loaded);

            var collision = FindOutputCollision(loaded, relativeOutputs);
            if (collision is not null)
                return ClosedSetResult.Failed(collision, loadFailures);

            if (baseSettings.Signing.Enabled)
            {
                try
                {
                    RewriteReferenceTokens(loaded, AssemblySigner.LoadKey(baseSettings.Signing));
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogError("Could not load the signing key ({ExceptionType})", ex.GetType().Name);
                    return ClosedSetResult.Failed($"Failed to load the signing key: {ex.Message}", loadFailures);
                }
            }

            HashSet<string>? closedSetXamlTypes = null;

            for (var i = 0; i < loaded.Count; i++)
            {
                var item = loaded[i];
                var settings = CloneModuleSettings(
                    baseSettings, item, hasEntryPoint, referencedByExe, forcePreservePublic);

                var context = PipelineContext.ForAssembly(item.Module, settings);
                context.InputPath = item.Input.AssemblyPath;
                context.OutputPath = relativeOutputs[i];
                context.WebcilMetadata = item.WebcilMetadata;
                if (item.WebcilMetadata is not null && settings.RuntimeProfile != RuntimeProfile.BlazorWasm)
                {
                    SettingsPreparer.ApplyWebcilBlazorGating(settings, context.Warnings, _logger);
                }
                else
                {
                    context.Warnings.AddRange(SettingsPreparer.ApplyRuntimeProfileGating(settings, _logger));
                }

                // The cache covers a single assembly or a merge only. One note per run, so on the first module.
                if (i == 0 && baseSettings.Incremental.Enabled)
                {
                    context.Warnings.Add(ObfuscationWarnings.ClosedSetCacheNote);
                    _logger.LogInformation("Incremental cache not used: a closed set is never cached");
                }

                if (settings.SymbolRenaming.PreserveXaml && item.Input.Hints.XamlTypes is { Count: > 0 })
                {
                    closedSetXamlTypes ??= new HashSet<string>(StringComparer.Ordinal);
                    closedSetXamlTypes.UnionWith(item.Input.Hints.XamlTypes);
                }

                jobs.Add(new ModuleJob(item, settings, relativeOutputs[i], context));
            }

            if (closedSetXamlTypes is { Count: > 0 })
            {
                foreach (var job in jobs)
                {
                    job.Context.XamlExcludedTypes.UnionWith(closedSetXamlTypes);
                }
            }

            // Phase 1: Pre-rename passes (< SymbolRenaming) across all modules while original names apply
            // and so each module's PipelineContext records its injected runtime helpers.
            for (var i = 0; i < jobs.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var job = jobs[i];
                var phase1Result = await _pipeline.ExecutePhaseRangeAsync(
                    job.Context,
                    int.MinValue,
                    (int)ObfuscationPhase.SymbolRenaming,
                    cancellationToken).ConfigureAwait(false);
                if (!phase1Result.Success)
                {
                    // The error text can name symbols or paths from the input, so it is not logged.
                    _logger.LogError("Closed-set pipeline failed for module {Index} of {Count}", i + 1, jobs.Count);
                    return ClosedSetResult.Failed(
                        phase1Result.ErrorMessage ?? "Pipeline failed.",
                        loadFailures,
                        BuildPartialModuleResults(jobs, i, phase1Result),
                        BuildCombinedSymbolMap(jobs));
                }

                job.Elapsed += phase1Result.ElapsedTime;
            }

            // Phase 2: Closed-set symbol renaming across all modules using each module's own context.
            if (jobs.Any(static j => j.Settings.SymbolRenaming.Enabled))
            {
                try
                {
                    var renameInputs = jobs
                        .Select(static j => (Module: (ModuleDef)j.Loaded.Module, j.Settings, j.Context))
                        .ToList();
                    _renamer.RenameClosedSet(renameInputs, cancellationToken);
                    foreach (var job in jobs)
                    {
                        var renameEntry = job.Context.ProcessingTimes.LastOrDefault(
                            e => string.Equals(e.ObfuscatorName, _renamer.Name, StringComparison.Ordinal));
                        if (renameEntry is not null)
                            job.Elapsed += renameEntry.Duration;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError("Closed-set symbol renaming failed ({ExceptionType})", ex.GetType().Name);
                    return ClosedSetResult.Failed(
                        $"Closed-set symbol renaming failed: {ex.Message}",
                        loadFailures,
                        symbolMap: BuildCombinedSymbolMap(jobs));
                }
            }

            // Phase 3: Post-rename passes (> SymbolRenaming) across all modules.
            for (var i = 0; i < jobs.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var job = jobs[i];
                var phase3Result = await _pipeline.ExecutePhaseRangeAsync(
                    job.Context,
                    (int)ObfuscationPhase.SymbolRenaming + 1,
                    int.MaxValue,
                    cancellationToken).ConfigureAwait(false);
                if (!phase3Result.Success)
                {
                    // The error text can name symbols or paths from the input, so it is not logged.
                    _logger.LogError("Closed-set pipeline failed for module {Index} of {Count}", i + 1, jobs.Count);
                    return ClosedSetResult.Failed(
                        phase3Result.ErrorMessage ?? "Pipeline failed.",
                        loadFailures,
                        BuildPartialModuleResults(jobs, i, phase3Result),
                        BuildCombinedSymbolMap(jobs));
                }

                job.Elapsed += phase3Result.ElapsedTime;
            }

            if (jobs.Sum(static j => j.Context.Statistics.TotalTransformations) == 0 &&
                !jobs.Any(static j =>
                    j.Settings.Protection.AntiMetadataAnalysis &&
                    j.Context.WebcilMetadata is null &&
                    RuntimeProfileGating.AllowsPeMutation(j.Settings.RuntimeProfile)))
            {
                foreach (var job in jobs)
                    job.Context.Warnings.Add(ObfuscationWarnings.NoTransformations);
            }

            var symbolMap = BuildCombinedSymbolMap(jobs);
            var moduleResults = jobs.ConvertAll(static j => ToSuccessfulModuleResult(j, outputPath: null, packedLauncherPath: null));

            tempDir = Path.Combine(Path.GetTempPath(), $"obfy-closed-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            var unitySnapshots = new List<UnityLinkXmlGenerator.UnityLinkSnapshot>();
            for (var jobIndex = 0; jobIndex < jobs.Count; jobIndex++)
            {
                var job = jobs[jobIndex];
                cancellationToken.ThrowIfCancellationRequested();
                var tempPath = Path.Combine(tempDir, job.RelativeOutput);
                job.Context.OutputPath = tempPath;
                // SaveAsync disposes and nulls job.Context.Module, so inspect the entry point and link.xml helpers beforehand.
                var jobHasEntryPoint = HasEntryPoint(job.Loaded.Module);
                if (job.Settings.RuntimeProfile == RuntimeProfile.UnityIl2Cpp &&
                    job.Context.Module is not null &&
                    job.Context.InjectedHelperMap.Count > 0 &&
                    UnityLinkXmlGenerator.CaptureSnapshot(job.Context.Module, job.Context) is { } linkSnapshot)
                {
                    unitySnapshots.Add(linkSnapshot);
                }
                try
                {
                    await _assemblyProcessor.SaveAsync(job.Context, tempPath, cancellationToken).ConfigureAwait(false);
                    job.Loaded.Saved = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(
                        "Failed to save closed-set module {Index} of {Count} ({ExceptionType})",
                        jobIndex + 1, jobs.Count, ex.GetType().Name);
                    return ClosedSetResult.Failed(
                        $"Failed to save output: {ex.Message}",
                        loadFailures,
                        moduleResults,
                        symbolMap);
                }

                if (!job.Settings.Packing.Enabled)
                    continue;

                if (!jobHasEntryPoint)
                {
                    job.Context.Warnings.Add("Packing skipped: assembly has no entry point.");
                    continue;
                }

                try
                {
                    var finalDestPath = Path.Combine(outputDirectory, job.RelativeOutput);
                    job.PackedPath = PackingApplicator.Pack(
                        tempPath,
                        job.Settings,
                        job.Loaded.Input.AssemblyPath,
                        job.Context.Warnings,
                        out _,
                        reportedAssemblyPath: finalDestPath);
                    _logger.LogInformation("Packed closed-set module {Index} of {Count}", jobIndex + 1, jobs.Count);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(
                        "Packing failed for closed-set module {Index} of {Count} ({ExceptionType})",
                        jobIndex + 1, jobs.Count, ex.GetType().Name);
                    return ClosedSetResult.Failed(
                        $"Packing failed: {ex.Message}",
                        loadFailures,
                        moduleResults,
                        symbolMap);
                }
            }

            return CommitTempOutput(
                outputDirectory,
                tempDir,
                jobs,
                unitySnapshots,
                loadFailures,
                moduleResults,
                symbolMap,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Closed-set processing was cancelled");
            throw;
        }
        finally
        {
            foreach (var item in loaded)
            {
                if (!item.Saved)
                    item.Module.Dispose();
            }

            DeleteDirectory(tempDir);
        }
    }

    private async Task LoadRemainingAsync(
        IReadOnlyList<ClosedSetInput> inputs,
        List<LoadedModule> loaded,
        List<ClosedSetLoadFailure> loadFailures,
        CancellationToken cancellationToken)
    {
        var ctx = ModuleDef.CreateModuleContext();
        var resolver = (AssemblyResolver)ctx.AssemblyResolver;

        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var bytes = await File.ReadAllBytesAsync(input.AssemblyPath, cancellationToken).ConfigureAwait(false);
                WebcilMetadata? webcilMetadata = null;
                var isWasmExtension = Path.GetExtension(input.AssemblyPath).Equals(".wasm", StringComparison.OrdinalIgnoreCase);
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

                var module = ModuleDefMD.Load(bytes, ctx);
                module.Location = input.AssemblyPath;
                resolver.AddToCache(module);
                loaded.Add(new LoadedModule(input, module, webcilMetadata));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Failed to load a closed-set member ({ExceptionType})", ex.GetType().Name);
                loadFailures.Add(new ClosedSetLoadFailure
                {
                    Path = input.AssemblyPath,
                    Message = ex.Message
                });
            }
        }

        // Only attach modern .NET shared-framework paths to the shared resolver when EVERY
        // closed-set assembly targets modern .NET, preventing .NET BCL pollution in mixed sets.
        if (loadFailures.Count == 0 &&
            loaded.Count > 0 &&
            loaded.All(static item => FrameworkReferences.IsModernNet(item.Module)))
        {
            foreach (var item in loaded.OrderByDescending(
                         static m => FrameworkReferences.TryGetModernNetTargetVersion(m.Module)?.Major ?? 0))
            {
                AssemblyProcessor.AddModernRuntimeSearchPath(item.Module, resolver);
            }
        }
    }

    private static ObfySettings CloneModuleSettings(
        ObfySettings baseSettings,
        LoadedModule item,
        bool hasEntryPoint,
        HashSet<string> referencedByExe,
        bool forcePreservePublic)
    {
        var preservePublic = forcePreservePublic || baseSettings.SymbolRenaming.PreservePublicApi;
        var settings = SolutionHintApplier.Overlay(baseSettings, item.Input.Hints, preservePublic);

        if (!hasEntryPoint)
            settings.SymbolRenaming.PreservePublicApi = true;
        else if (item.Module.Assembly?.Name?.String is { } assemblyName
                 && referencedByExe.Contains(assemblyName))
        {
            settings.SymbolRenaming.PreservePublicApi = preservePublic;
        }
        else if (!HasEntryPoint(item.Module))
        {
            // Extra assemblies not referenced by an in-set exe stay library-mode.
            settings.SymbolRenaming.PreservePublicApi = true;
        }

        return settings;
    }

    /// <summary>
    /// Every member is re-signed with the same key, so its public key token changes. A reference from one
    /// member to another must name the new token or the CLR (.NET Framework) refuses to bind it, and
    /// <see cref="System.Runtime.CompilerServices.InternalsVisibleToAttribute"/> targeting a member of the set
    /// must carry the new public key so friend access continues to work after signing.
    /// </summary>
    private static void RewriteReferenceTokens(List<LoadedModule> loaded, StrongNameKey key)
    {
        var token = new PublicKey(key.PublicKey).Token;
        var publicKeyHex = BitConverter.ToString(key.PublicKey).Replace("-", string.Empty).ToLowerInvariant();
        var memberNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in loaded)
        {
            if (item.Module.Assembly?.Name?.String is { Length: > 0 } name)
                memberNames.Add(name);
        }

        foreach (var item in loaded)
        {
            foreach (var assemblyRef in item.Module.GetAssemblyRefs())
            {
                if (assemblyRef.Name?.String is { } refName && memberNames.Contains(refName))
                    assemblyRef.PublicKeyOrToken = token;
            }

            RewriteInternalsVisibleTo(item.Module.Assembly, memberNames, publicKeyHex);
        }
    }

    private static void RewriteInternalsVisibleTo(
        AssemblyDef? assembly,
        HashSet<string> memberNames,
        string publicKeyHex)
    {
        if (assembly is null)
            return;

        foreach (var attr in assembly.CustomAttributes)
        {
            if (!string.Equals(
                    attr.TypeFullName,
                    "System.Runtime.CompilerServices.InternalsVisibleToAttribute",
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Count == 0)
                continue;

            var current = attr.ConstructorArguments[0].Value switch
            {
                UTF8String utf => utf.String,
                string text => text,
                _ => null
            };
            if (string.IsNullOrWhiteSpace(current))
                continue;

            var comma = current.IndexOf(',');
            var friendName = (comma < 0 ? current : current[..comma]).Trim();
            if (!memberNames.Contains(friendName))
                continue;

            var arg = attr.ConstructorArguments[0];
            attr.ConstructorArguments[0] = new CAArgument(
                arg.Type,
                new UTF8String($"{friendName}, PublicKey={publicKeyHex}"));
        }
    }

    private static HashSet<string> FindAssembliesReferencedByEntryPoints(List<LoadedModule> loaded)
    {
        var byName = new Dictionary<string, List<LoadedModule>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in loaded)
        {
            if (item.Module.Assembly?.Name?.String is not { Length: > 0 } name)
                continue;
            if (!byName.TryGetValue(name, out var list))
            {
                list = [];
                byName[name] = list;
            }

            list.Add(item);
        }

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<LoadedModule>();
        var visited = new HashSet<LoadedModule>();

        foreach (var item in loaded)
        {
            if (HasEntryPoint(item.Module) && visited.Add(item))
                queue.Enqueue(item);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var selfName = current.Module.Assembly?.Name?.String;
            foreach (var assemblyRef in current.Module.GetAssemblyRefs())
            {
                var refName = assemblyRef.Name?.String;
                if (string.IsNullOrEmpty(refName) || !byName.TryGetValue(refName, out var targets))
                    continue;
                if (selfName is not null && refName.Equals(selfName, StringComparison.OrdinalIgnoreCase))
                    continue;

                referenced.Add(refName);
                foreach (var target in targets)
                {
                    if (visited.Add(target))
                        queue.Enqueue(target);
                }
            }
        }

        return referenced;
    }

    private static List<ObfuscationResult> BuildPartialModuleResults(
        List<ModuleJob> jobs,
        int failedIndex,
        ObfuscationResult failedResult)
    {
        var results = new List<ObfuscationResult>(failedIndex + 1);
        for (var i = 0; i < failedIndex; i++)
            results.Add(ToSuccessfulModuleResult(jobs[i], outputPath: null, packedLauncherPath: null));
        results.Add(failedResult);
        return results;
    }

    private static Dictionary<string, string> BuildCombinedSymbolMap(List<ModuleJob> jobs)
    {
        var targetsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var collidingKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var job in jobs)
        {
            foreach (var (key, target) in job.Context.SymbolMap)
            {
                if (collidingKeys.Contains(key))
                    continue;

                if (targetsByKey.TryGetValue(key, out var existing))
                {
                    if (!string.Equals(existing, target, StringComparison.Ordinal))
                        collidingKeys.Add(key);
                }
                else
                {
                    targetsByKey[key] = target;
                }
            }
        }

        var combined = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            foreach (var (key, target) in job.Context.SymbolMap)
            {
                if (!collidingKeys.Contains(key))
                {
                    combined[key] = target;
                    continue;
                }

                combined[DisambiguateSymbolMapKey(key, job.RelativeOutput)] = target;
            }
        }

        return combined;
    }

    private static string DisambiguateSymbolMapKey(string key, string moduleLabel)
    {
        var colon = key.IndexOf(':');
        if (colon > 0 && colon < key.Length - 1)
            return $"{key[..(colon + 1)]}[{moduleLabel}] {key[(colon + 1)..]}";

        return $"{key} [{moduleLabel}]";
    }

    private ClosedSetResult CommitTempOutput(
        string outputDirectory,
        string tempDir,
        List<ModuleJob> jobs,
        List<UnityLinkXmlGenerator.UnityLinkSnapshot> unitySnapshots,
        List<ClosedSetLoadFailure> loadFailures,
        List<ObfuscationResult> moduleResults,
        Dictionary<string, string> symbolMap,
        CancellationToken cancellationToken)
    {
        var filesToCommit = new List<(string Source, string Destination)>(jobs.Count * 2 + 1);
        foreach (var job in jobs)
        {
            var source = Path.Combine(tempDir, job.RelativeOutput);
            var dest = Path.Combine(outputDirectory, job.RelativeOutput);
            filesToCommit.Add((source, dest));
            foreach (var sidecar in PackingApplicator.SidecarPaths(source, job.Settings.Packing))
            {
                if (!File.Exists(sidecar))
                    continue;
                var destSidecar = Path.Combine(
                    Path.GetDirectoryName(dest) ?? outputDirectory,
                    Path.GetFileName(sidecar));
                filesToCommit.Add((sidecar, destSidecar));
            }
        }

        if (unitySnapshots.Count > 0)
        {
            var destLinkXml = Path.Combine(outputDirectory, "link.xml");
            var linkContent = File.Exists(destLinkXml) ? File.ReadAllText(destLinkXml) : null;
            foreach (var snapshot in unitySnapshots)
                linkContent = UnityLinkXmlGenerator.MergeXml(linkContent, snapshot.AssemblyName, snapshot.HelperTypeFullNames);

            if (linkContent is not null)
            {
                var tempLinkXml = Path.Combine(tempDir, $"link.xml.obfy-{Guid.NewGuid():N}.tmp");
                File.WriteAllText(tempLinkXml, linkContent, System.Text.Encoding.UTF8);
                filesToCommit.Add((tempLinkXml, destLinkXml));
                _logger.LogInformation("Unity link.xml prepared for {Count} assembly(ies)", unitySnapshots.Count);
            }
        }

        try
        {
            Directory.CreateDirectory(outputDirectory);
            TransactionalFileCommit.Commit(
                filesToCommit,
                onRestoreError: ex => _logger.LogError(
                    "Failed to restore a closed-set output from its backup ({ExceptionType})", ex.GetType().Name),
                onBackupDeleteError: ex => _logger.LogWarning(
                    "Failed to delete a closed-set backup file ({ExceptionType})", ex.GetType().Name),
                cancellationToken);
        }
        catch (TransactionalFileCommit.CommitException ex)
        {
            _logger.LogError(
                "Failed to commit closed-set output ({ExceptionType})",
                (ex.InnerException ?? ex).GetType().Name);
            return ClosedSetResult.Failed(ex.Message, loadFailures, moduleResults, symbolMap);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Failed to commit closed-set output ({ExceptionType})", ex.GetType().Name);
            return ClosedSetResult.Failed($"Failed to save output: {ex.Message}", loadFailures, moduleResults, symbolMap);
        }

        var finalResults = new List<ObfuscationResult>(jobs.Count);
        foreach (var job in jobs)
        {
            var dest = Path.Combine(outputDirectory, job.RelativeOutput);
            finalResults.Add(ToSuccessfulModuleResult(job, dest, PackedPathForCommit(job, dest)));
        }

        return ClosedSetResult.Succeeded(finalResults, loadFailures, symbolMap);
    }

    private static string? PackedPathForCommit(ModuleJob job, string dest)
    {
        if (job.PackedPath is null)
            return null;
        return job.Settings.Packing.IsPortable
            ? ManagedLauncherPacker.LauncherPathFor(dest)
            : dest;
    }

    private static ObfuscationResult ToSuccessfulModuleResult(
        ModuleJob job, string? outputPath, string? packedLauncherPath)
    {
        var context = job.Context;
        return ObfuscationResult.Successful(
            context.Statistics,
            inputPath: job.Loaded.Input.AssemblyPath,
            outputPath: outputPath,
            elapsedTime: job.Elapsed,
            processingTimes: [.. context.ProcessingTimes],
            skippedItems: [.. context.SkippedItems],
            symbolMap: new Dictionary<string, string>(context.SymbolMap),
            warnings: [.. context.Warnings],
            packedLauncherPath: packedLauncherPath);
    }

    private static string? FindOutputCollision(List<LoadedModule> loaded, IReadOnlyList<string> relativeOutputs)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < loaded.Count; i++)
        {
            if (seen.TryGetValue(relativeOutputs[i], out var first))
            {
                return $"Output path collision '{relativeOutputs[i]}' for '{first}' and '{loaded[i].Input.AssemblyPath}'.";
            }

            seen[relativeOutputs[i]] = loaded[i].Input.AssemblyPath;
        }

        return null;
    }

    private static IReadOnlyList<string> AssignRelativeOutputPaths(List<LoadedModule> loaded)
        => PlanRelativeOutputPaths([.. loaded.Select(static m => m.Input.AssemblyPath)]);

    /// <summary>
    /// Where each assembly of a closed set lands under the output folder, relative to it, in input order: its file name,
    /// or <c>{tfm or parent folder}\{file name}</c> when two assemblies share a name. The one rule the run writes by, so a
    /// caller can plan the outputs without running anything.
    /// </summary>
    public static IReadOnlyList<string> PlanRelativeOutputPaths(IReadOnlyList<string> assemblyPaths)
    {
        ArgumentNullException.ThrowIfNull(assemblyPaths);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var assemblyPath in assemblyPaths)
        {
            var fileName = Path.GetFileName(assemblyPath);
            counts[fileName] = counts.GetValueOrDefault(fileName) + 1;
        }

        var relative = new string[assemblyPaths.Count];
        for (var i = 0; i < assemblyPaths.Count; i++)
        {
            var path = assemblyPaths[i];
            var fileName = Path.GetFileName(path);
            if (counts[fileName] == 1)
            {
                relative[i] = fileName;
                continue;
            }

            var tfm = ClosedSetPath.FindTfmSegment(path);
            if (!string.IsNullOrEmpty(tfm))
            {
                relative[i] = Path.Combine(tfm, fileName);
                continue;
            }

            var parent = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path)));
            relative[i] = string.IsNullOrEmpty(parent) ? fileName : Path.Combine(parent, fileName);
        }

        return relative;
    }

    private static bool HasEntryPoint(ModuleDef module)
        => module.EntryPoint is not null
            || module.Kind is ModuleKind.Console or ModuleKind.Windows;

    private void DeleteDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            return;

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to delete the closed-set temp directory ({ExceptionType})", ex.GetType().Name);
        }
    }

    private sealed class LoadedModule(ClosedSetInput input, ModuleDefMD module, WebcilMetadata? webcilMetadata = null)
    {
        public ClosedSetInput Input { get; } = input;
        public ModuleDefMD Module { get; } = module;
        public WebcilMetadata? WebcilMetadata { get; } = webcilMetadata;
        public bool Saved { get; set; }
    }

    private sealed class ModuleJob(
        LoadedModule loaded,
        ObfySettings settings,
        string relativeOutput,
        PipelineContext context)
    {
        public LoadedModule Loaded { get; } = loaded;
        public ObfySettings Settings { get; } = settings;
        public string RelativeOutput { get; } = relativeOutput;
        public PipelineContext Context { get; } = context;
        public TimeSpan Elapsed { get; set; }
        public string? PackedPath { get; set; }
    }
}
