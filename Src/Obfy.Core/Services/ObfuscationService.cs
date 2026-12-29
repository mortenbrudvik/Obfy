using System.Text.Json;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Pipeline;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Default implementation of the obfuscation service.
/// </summary>
public class ObfuscationService : IObfuscationService
{
    private readonly IAssemblyProcessor _assemblyProcessor;
    private readonly ISourceProcessor _sourceProcessor;
    private readonly IObfuscationRunScopeFactory _scopeFactory;
    private readonly IAssemblyMerger _assemblyMerger;
    private readonly ILogger<ObfuscationService> _logger;
    private readonly IncrementalCacheCoordinator _cache;

    public ObfuscationService(
        IAssemblyProcessor assemblyProcessor,
        ISourceProcessor sourceProcessor,
        IObfuscationRunScopeFactory scopeFactory,
        IAssemblyMerger assemblyMerger,
        ILogger<ObfuscationService> logger)
    {
        _assemblyProcessor = assemblyProcessor ?? throw new ArgumentNullException(nameof(assemblyProcessor));
        _sourceProcessor = sourceProcessor ?? throw new ArgumentNullException(nameof(sourceProcessor));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _assemblyMerger = assemblyMerger ?? throw new ArgumentNullException(nameof(assemblyMerger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _cache = new IncrementalCacheCoordinator(_logger);
    }

    public ObfuscationService(
        IAssemblyProcessor assemblyProcessor,
        ISourceProcessor sourceProcessor,
        IObfuscationPipeline pipeline,
        IAssemblyMerger assemblyMerger,
        ILogger<ObfuscationService> logger,
        IClosedSetProcessor closedSetProcessor)
        : this(
            assemblyProcessor,
            sourceProcessor,
            new NonOwningRunScopeFactory(pipeline, closedSetProcessor),
            assemblyMerger,
            logger)
    {
    }

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(
        string inputPath,
        string? outputPath,
        ObfySettings settings,
        CancellationToken cancellationToken = default) =>
        ObfuscateAsync(inputPath, outputPath, settings, ObfuscationRunOptions.Default, cancellationToken);

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(
        string inputPath,
        string? outputPath,
        ObfySettings settings,
        ObfuscationRunOptions options,
        CancellationToken cancellationToken = default) =>
        ObfuscateCoreAsync(
            inputPath,
            outputPath,
            settings,
            options,
            dependencySearchDirectories: null,
            runtimeConfigSourcePath: inputPath,
            cancellationToken);

    private readonly record struct PreparedRunOutcome(ObfuscationResult Result, int PackingWarnings);

    private async Task<ObfuscationResult> ObfuscateCoreAsync(
        string inputPath,
        string? outputPath,
        ObfySettings settings,
        ObfuscationRunOptions options,
        IReadOnlyList<string>? dependencySearchDirectories,
        string runtimeConfigSourcePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The log keeps Debug and above: no path, no exception text. Counts, stages and exception types only.
        _logger.LogInformation("Starting obfuscation run");

        var isDirectory = Directory.Exists(inputPath);
        if (!File.Exists(inputPath) && !isDirectory)
        {
            return ObfuscationResult.Failed($"Input file not found: {inputPath}");
        }

        ObfuscationTarget target;
        try
        {
            target = ObfuscationTarget.ForFile(inputPath, outputPath, isDirectory);
        }
        catch (ArgumentException ex)
        {
            _logger.LogError("Unsupported input target ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed(ex.Message, ex);
        }

        if (!SettingsPreparer.TryCloneAndValidate(settings, _logger, out var prepared, out var errorMessage, out var errorException))
            return ObfuscationResult.Failed(errorMessage!, errorException);

        List<string> gatingWarnings;
        if (target.TargetType == TargetType.Assembly &&
            WebcilContainer.IsWebcilInputPath(inputPath) &&
            prepared!.RuntimeProfile != RuntimeProfile.BlazorWasm)
        {
            gatingWarnings = new List<string>();
            SettingsPreparer.ApplyWebcilBlazorGating(prepared, gatingWarnings, _logger);
        }
        else
        {
            gatingWarnings = SettingsPreparer.ApplyRuntimeProfileGating(prepared!, _logger);
        }

        var outcome = await ObfuscatePreparedCoreAsync(
            inputPath,
            outputPath,
            target,
            isDirectory,
            prepared!,
            gatingWarnings,
            options,
            dependencySearchDirectories,
            runtimeConfigSourcePath,
            extraExcludeStems: null,
            cancellationToken).ConfigureAwait(false);
        return outcome.Result;
    }

    /// <summary>
    /// Runs obfuscation using settings that have already been cloned, leveled, validated, and
    /// runtime-profile gated by the caller (e.g. <see cref="MergeAndObfuscateAsync"/> or
    /// <see cref="ObfuscateCoreAsync"/>), avoiding redundant preparation/gating.
    /// </summary>
    private async Task<PreparedRunOutcome> ObfuscatePreparedCoreAsync(
        string inputPath,
        string? outputPath,
        ObfuscationTarget target,
        bool isDirectory,
        ObfySettings settings,
        List<string> gatingWarnings,
        ObfuscationRunOptions options,
        IReadOnlyList<string>? dependencySearchDirectories,
        string runtimeConfigSourcePath,
        IReadOnlyCollection<string>? extraExcludeStems,
        CancellationToken cancellationToken)
    {
        // One cache key per run, from the settings the pipeline will actually use (after profile gating) and
        // the input as it is before the run starts. The same key serves the hit check and the write.
        var effectiveOutput = outputPath ?? GenerateOutputPath(inputPath);
        var cacheCheck = _cache.PrepareSingleFile(
            inputPath, effectiveOutput, isDirectory, target.TargetType, settings, gatingWarnings, options);
        if (cacheCheck.HitResult is not null)
            return new PreparedRunOutcome(cacheCheck.HitResult, PackingWarnings: 0);

        PipelineContext context;

        try
        {
            context = target.TargetType switch
            {
                TargetType.Assembly => await _assemblyProcessor.LoadAsync(inputPath, settings, cancellationToken).ConfigureAwait(false),
                TargetType.SourceCode => await _sourceProcessor.LoadAsync(inputPath, settings, cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unsupported target type: {target.TargetType}")
            };

            context.InputPath = inputPath;
            context.OutputPath = effectiveOutput;
            if (dependencySearchDirectories is { Count: > 0 })
                context.DependencySearchDirectories.AddRange(dependencySearchDirectories);
            context.Warnings.AddRange(gatingWarnings);
            if (target.TargetType == TargetType.Assembly &&
                context.WebcilMetadata is not null &&
                settings.RuntimeProfile != RuntimeProfile.BlazorWasm)
            {
                SettingsPreparer.ApplyWebcilBlazorGating(settings, context.Warnings, _logger);
            }
            if (cacheCheck.CacheNote is not null)
                context.Warnings.Add(cacheCheck.CacheNote);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Failed to load input ({ExceptionType})", ex.GetType().Name);
            return new PreparedRunOutcome(
                ObfuscationResult.Failed($"Failed to load input: {ex.Message}", ex),
                PackingWarnings: 0);
        }

        if (target.TargetType == TargetType.Assembly &&
            context.Module is not null &&
            ProtectedInputGuard.ContainsInjectedHelpers(context.Module))
        {
            DisposeModule(context);
            _logger.LogWarning("Input already contains Obfy runtime helper types; run refused");
            return new PreparedRunOutcome(
                ObfuscationResult.Failed(ProtectedInputGuard.Refusal(inputPath)),
                PackingWarnings: 0);
        }

        var effectiveSeed = (settings.Reproducible || !string.IsNullOrWhiteSpace(settings.Seed))
            ? ObfyRandom.ResolveSeed(settings, ObfyRandom.ComputeFilesFingerprint([inputPath]))
            : null;
        using var randomScope = ObfyRandom.EnterScope(effectiveSeed, Path.GetFileName(inputPath));
        using var runScope = _scopeFactory.CreateScope();
        try
        {
            // Execute the pipeline
            var result = await runScope.Pipeline.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                return new PreparedRunOutcome(result, PackingWarnings: 0);
            }

            var saveOutcome = await SaveAndPackAsync(
                context,
                target.TargetType,
                effectiveOutput,
                settings,
                runtimeConfigSourcePath,
                extraExcludeStems,
                cancellationToken).ConfigureAwait(false);
            if (saveOutcome.Failure is not null)
                return new PreparedRunOutcome(saveOutcome.Failure, PackingWarnings: 0);

            if (context.Statistics.TotalTransformations == 0)
                context.Warnings.Add(ObfuscationWarnings.NoTransformations);

            if (cacheCheck.CacheKey is not null)
            {
                _cache.RecordSingleFile(
                    inputPath,
                    effectiveOutput,
                    cacheCheck.KeySettings!,
                    cacheCheck.CacheKey,
                    context,
                    gatingWarnings.Count,
                    saveOutcome.PackingWarnings,
                    cacheCheck.CacheNote);
            }

            return new PreparedRunOutcome(
                ObfuscationResult.Successful(
                    context.Statistics,
                    inputPath: inputPath,
                    outputPath: effectiveOutput,
                    elapsedTime: result.ElapsedTime,
                    processingTimes: context.ProcessingTimes.ToList(),
                    skippedItems: context.SkippedItems.ToList(),
                    symbolMap: new Dictionary<string, string>(context.SymbolMap),
                    warnings: context.Warnings.ToList(),
                    packedLauncherPath: saveOutcome.PackedPath,
                    privatePdbPath: context.PrivatePdbPath,
                    detectedFrameworks: context.DetectedFrameworks.ToList(),
                    reflectionRisks: context.ReflectionRisks.ToList()),
                saveOutcome.PackingWarnings);
        }
        finally
        {
            // The loaded module holds native resources. SaveAsync disposes and nulls it on the
            // success path; dispose here too so a pipeline/write failure cannot leak it.
            DisposeModule(context);
        }
    }

    private async Task<(ObfuscationResult? Failure, string? PackedPath, int PackingWarnings)> SaveAndPackAsync(
        PipelineContext context,
        TargetType targetType,
        string effectiveOutput,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        IReadOnlyCollection<string>? extraExcludeStems,
        CancellationToken cancellationToken)
    {
        if (targetType == TargetType.Assembly && settings.Packing.Enabled)
        {
            return await SaveAndPackStagedAsync(
                context,
                effectiveOutput,
                settings,
                runtimeConfigSourcePath,
                extraExcludeStems,
                cancellationToken).ConfigureAwait(false);
        }

        try
        {
            _cache.InvalidateForAssemblySave(targetType, effectiveOutput, context.Warnings);

            var unityLinkSnapshot = targetType == TargetType.Assembly &&
                                    settings.RuntimeProfile == RuntimeProfile.UnityIl2Cpp &&
                                    context.Module is not null &&
                                    context.InjectedHelperMap.Count > 0
                ? UnityLinkXmlGenerator.CaptureSnapshot(context.Module, context)
                : null;

            switch (targetType)
            {
                case TargetType.Assembly:
                    await _assemblyProcessor.SaveAsync(context, effectiveOutput, cancellationToken).ConfigureAwait(false);
                    break;
                case TargetType.SourceCode:
                    await _sourceProcessor.SaveAsync(context, effectiveOutput, cancellationToken).ConfigureAwait(false);
                    break;
            }

            if (unityLinkSnapshot is { } linkSnapshot)
            {
                UnityLinkXmlGenerator.WriteSnapshotAlongside(effectiveOutput, linkSnapshot);
                _logger.LogInformation(
                    "Unity link.xml updated for {Count} injected helper type(s)",
                    linkSnapshot.HelperTypeFullNames.Count);
            }

            _logger.LogInformation("Obfuscation completed; output written");

            if (settings.Packing.Enabled && targetType != TargetType.Assembly)
            {
                context.Warnings.Add(
                    "Packing skipped: it applies only to assemblies with an entry point, not source.");
                _logger.LogWarning("Packing enabled but the target is {Type}", targetType);
            }

            return (null, null, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Failed to save obfuscated output ({ExceptionType})", ex.GetType().Name);
            return (ObfuscationResult.Failed($"Failed to save output: {ex.Message}", ex), null, 0);
        }
    }

    /// <summary>
    /// Saves the obfuscated PE and runs packing inside a staging temp directory, committing the
    /// packed executable, <c>.runtimeconfig.json</c>, and (for portable packing) payload assembly
    /// to <paramref name="effectiveOutput"/> only after packing succeeds. On any packing failure,
    /// the destination and any existing incremental cache remain untouched.
    /// </summary>
    private async Task<(ObfuscationResult? Failure, string? PackedPath, int PackingWarnings)> SaveAndPackStagedAsync(
        PipelineContext context,
        string effectiveOutput,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        IReadOnlyCollection<string>? extraExcludeStems,
        CancellationToken cancellationToken)
    {
        var effectiveFull = Path.GetFullPath(effectiveOutput);
        var effectiveDir = Path.GetDirectoryName(effectiveFull);
        var stagingParent = !string.IsNullOrEmpty(effectiveDir) && Directory.Exists(effectiveDir)
            ? effectiveDir
            : Path.GetTempPath();
        var stagingDir = Path.Combine(stagingParent, $".obfy-pack-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(stagingDir);
            var stagedOutput = Path.Combine(stagingDir, Path.GetFileName(effectiveFull));
            await _assemblyProcessor.SaveAsync(context, stagedOutput, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Obfuscation completed; output written");

            string packedPath;
            int packingWarnings;
            NativePacker.SelfContainedRuntimeInfo? deferredRuntime;
            var runtimeExcludeStems = CollectRuntimeExcludeStems(context, effectiveFull, extraExcludeStems);
            try
            {
                packedPath = PackingApplicator.Pack(
                    stagedOutput,
                    settings,
                    runtimeConfigSourcePath,
                    context.Warnings,
                    out packingWarnings,
                    reportedAssemblyPath: effectiveOutput,
                    methodEncryption: context.MethodEncryptionMetadata,
                    deferRuntimeStaging: true,
                    out deferredRuntime,
                    methodEncryptionParams: context.MethodEncryptionParams,
                    hostDigestMarker: context.AntiTamperHostDigestMarker,
                    runtimeExcludeStems: runtimeExcludeStems,
                    nativeVmPayload: context.NativeVmPayload);
                _logger.LogInformation("Packed output written");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Packing failed ({ExceptionType})", ex.GetType().Name);
                return (ObfuscationResult.Failed($"Packing failed: {ex.Message}", ex), null, 0);
            }

            _cache.Invalidate(effectiveOutput, context.Warnings);

            var destDir = Path.GetDirectoryName(effectiveFull) ?? string.Empty;
            using var runtimeTx = deferredRuntime is { } rt
                ? NativePacker.StageSelfContainedRuntime(
                    rt,
                    destDir,
                    Path.GetFileNameWithoutExtension(runtimeConfigSourcePath),
                    runtimeExcludeStems)
                : null;

            var commitFiles = BuildPackedCommitList(stagedOutput, effectiveFull, settings.Packing);
            TransactionalFileCommit.Commit(
                commitFiles,
                onRestoreError: ex => _logger.LogError(
                    "Failed to restore packed output from backup ({ExceptionType})", ex.GetType().Name),
                onBackupDeleteError: ex => _logger.LogWarning(
                    "Failed to delete packed backup file ({ExceptionType})", ex.GetType().Name),
                cancellationToken);

            runtimeTx?.Complete(context.Warnings);

            return (null, packedPath, packingWarnings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Failed to save obfuscated output ({ExceptionType})", ex.GetType().Name);
            var message = ex is TransactionalFileCommit.CommitException
                ? ex.Message
                : $"Failed to save output: {ex.Message}";
            return (ObfuscationResult.Failed(message, ex), null, 0);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                    Directory.Delete(stagingDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Failed to clean up packing staging directory ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    private static HashSet<string> CollectRuntimeExcludeStems(
        PipelineContext context,
        string effectiveFull,
        IReadOnlyCollection<string>? extraExcludeStems)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var stems = new HashSet<string>(comparer);

        void AddStem(string? stem)
        {
            if (!string.IsNullOrWhiteSpace(stem))
                stems.Add(stem.Trim());
        }

        AddStem(Path.GetFileNameWithoutExtension(effectiveFull));
        AddStem(Path.GetFileNameWithoutExtension(context.InputPath));
        if (extraExcludeStems is not null)
        {
            foreach (var stem in extraExcludeStems)
                AddStem(stem);
        }

        if (context.EmbeddedDependencies is { } embedded)
        {
            foreach (var simpleName in embedded.SimpleNameToResourceName.Keys)
                AddStem(simpleName);
        }

        return stems;
    }

    private static List<(string Source, string Destination)> BuildPackedCommitList(
        string stagedOutput,
        string effectiveFull,
        PackingSettings packing)
    {
        var stagedPacked = packing.IsPosixNative
            ? NativePacker.OutputPathFor(stagedOutput, packing.Rid)
            : stagedOutput;
        var destPacked = packing.IsPosixNative
            ? NativePacker.OutputPathFor(effectiveFull, packing.Rid)
            : effectiveFull;
        var files = new List<(string Source, string Destination)>(3)
        {
            (stagedPacked, destPacked)
        };

        var stagedSidecars = PackingApplicator.SidecarPaths(stagedOutput, packing).ToList();
        var destSidecars = PackingApplicator.SidecarPaths(effectiveFull, packing).ToList();
        for (var i = 0; i < stagedSidecars.Count; i++)
        {
            if (File.Exists(stagedSidecars[i]))
                files.Add((stagedSidecars[i], destSidecars[i]));
        }

        return files;
    }

    private static void DisposeModule(PipelineContext context)
    {
        context.MethodEncryptionMetadata?.ClearMasterKey();
        context.MethodEncryptionParams?.Clear();
        if (context.Module is IDisposable module)
        {
            module.Dispose();
            context.Module = null;
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ObfuscationResult>> ObfuscateBatchAsync(
        IEnumerable<string> inputPaths,
        string outputDirectory,
        ObfySettings settings,
        CancellationToken cancellationToken = default)
    {
        var slots = new List<(BatchSlotKind Kind, int Index, ObfuscationResult? DirectResult)>();
        var sources = new List<string>();
        var assemblies = new List<string>();
        var sourceSlotAdded = false;

        foreach (var inputPath in inputPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsCSharpFile(inputPath))
            {
                sources.Add(inputPath);
                if (!sourceSlotAdded)
                {
                    slots.Add((BatchSlotKind.SourceGroup, 0, null));
                    sourceSlotAdded = true;
                }
                continue;
            }

            if (IsAssemblyFile(inputPath))
            {
                assemblies.Add(inputPath);
                slots.Add((BatchSlotKind.Assembly, assemblies.Count - 1, null));
                continue;
            }

            var outputPath = Path.Combine(outputDirectory, Path.GetFileName(TrimTrailingDirectorySeparators(inputPath)));
            var single = await ObfuscateAsync(inputPath, outputPath, settings, cancellationToken).ConfigureAwait(false);
            slots.Add((BatchSlotKind.Other, -1, single));
        }

        ObfuscationResult? sourceResult = null;
        if (sources.Count == 1)
        {
            var single = sources[0];
            var outputPath = Path.Combine(outputDirectory, Path.GetFileName(TrimTrailingDirectorySeparators(single)));
            sourceResult = await ObfuscateAsync(single, outputPath, settings, cancellationToken).ConfigureAwait(false);
        }
        else if (sources.Count > 1)
        {
            sourceResult = await ObfuscateSourcesAsync(
                sources.ToArray(), outputDirectory, settings, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<ObfuscationResult> assemblyResults = [];
        if (assemblies.Count == 1)
        {
            var single = assemblies[0];
            var outputPath = Path.Combine(outputDirectory, Path.GetFileName(TrimTrailingDirectorySeparators(single)));
            assemblyResults =
            [
                await ObfuscateAsync(single, outputPath, settings, cancellationToken).ConfigureAwait(false)
            ];
        }
        else if (assemblies.Count > 1)
        {
            var closed = await ObfuscateClosedSetAsync(
                assemblies.Select(path => ClosedSetInput.From(path)).ToList(),
                outputDirectory,
                settings,
                forcePreservePublic: settings.SymbolRenaming.PreservePublicApi,
                cancellationToken).ConfigureAwait(false);

            if (closed.Success && closed.ModuleResults.Count == assemblies.Count)
            {
                assemblyResults = closed.ModuleResults;
            }
            else
            {
                var message = string.IsNullOrWhiteSpace(closed.ErrorMessage)
                    ? "Closed-set obfuscation failed."
                    : closed.ErrorMessage;
                assemblyResults = assemblies.Select(_ => ObfuscationResult.Failed(message)).ToList();
            }
        }

        var results = new List<ObfuscationResult>(slots.Count);
        foreach (var (kind, index, direct) in slots)
        {
            results.Add(kind switch
            {
                BatchSlotKind.SourceGroup => sourceResult!,
                BatchSlotKind.Assembly => assemblyResults[index],
                _ => direct!
            });
        }

        return results;
    }

    private enum BatchSlotKind
    {
        Other,
        SourceGroup,
        Assembly
    }

    /// <inheritdoc/>
    public async Task<ObfuscationResult> ObfuscateSourcesAsync(
        IReadOnlyList<string> inputPaths,
        string? outputDirectory,
        ObfySettings settings,
        CancellationToken cancellationToken = default)
    {
        if (inputPaths == null || inputPaths.Count == 0)
            return ObfuscationResult.Failed("No source files were provided.");

        if (!SettingsPreparer.TryPrepare(settings, _logger, out var prepared, out var gatingWarnings, out var failure))
            return failure!;

        settings = prepared!;

        var output = outputDirectory;
        if (string.IsNullOrWhiteSpace(output))
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(inputPaths[0])) ?? ".";
            output = Path.Combine(directory, "obfy-src");
        }

        PipelineContext context;
        try
        {
            context = await _sourceProcessor.LoadFilesAsync(inputPaths, settings, cancellationToken)
                .ConfigureAwait(false);
            context.OutputPath = output;
            context.Warnings.AddRange(gatingWarnings);
            if (settings.Incremental.Enabled)
            {
                // The cache covers a single assembly or a merge only: say so once, not nothing.
                context.Warnings.Add(ObfuscationWarnings.SourceCacheNote);
                _logger.LogInformation("Incremental cache not used: the input is C# source");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Failed to load source files ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Failed to load input: {ex.Message}", ex);
        }

        var effectiveSeed = (settings.Reproducible || !string.IsNullOrWhiteSpace(settings.Seed))
            ? ObfyRandom.ResolveSeed(settings, ObfyRandom.ComputeFilesFingerprint(inputPaths))
            : null;
        using var randomScope = ObfyRandom.EnterScope(effectiveSeed, "sources");
        using var runScope = _scopeFactory.CreateScope();
        try
        {
            var result = await runScope.Pipeline.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            if (!result.Success)
                return result;

            if (context.Statistics.TotalTransformations == 0)
                context.Warnings.Add(ObfuscationWarnings.NoTransformations);

            try
            {
                await _sourceProcessor.SaveAsync(context, output, cancellationToken).ConfigureAwait(false);
                if (settings.Packing.Enabled)
                {
                    context.Warnings.Add(
                        "Packing skipped: it applies only to assemblies with an entry point, not source.");
                }

                return ObfuscationResult.Successful(
                    context.Statistics,
                    inputPath: inputPaths[0],
                    outputPath: output,
                    elapsedTime: result.ElapsedTime,
                    processingTimes: context.ProcessingTimes.ToList(),
                    skippedItems: context.SkippedItems.ToList(),
                    symbolMap: new Dictionary<string, string>(context.SymbolMap),
                    warnings: context.Warnings.ToList(),
                    inputPaths: inputPaths.ToList());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Failed to save obfuscated source ({ExceptionType})", ex.GetType().Name);
                return ObfuscationResult.Failed($"Failed to save output: {ex.Message}", ex);
            }
        }
        finally
        {
            DisposeModule(context);
        }
    }

    private static bool IsCSharpFile(string path) =>
        Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsAssemblyFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".wasm", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public async Task WriteSymbolMapAsync(Dictionary<string, string> symbolMap, string outputPath)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        // Sort keys ordinally so symbol maps are deterministic across runs and platforms.
        var sorted = new SortedDictionary<string, string>(symbolMap, StringComparer.Ordinal);
        var json = JsonSerializer.Serialize(sorted, options);
        await File.WriteAllTextAsync(outputPath, json).ConfigureAwait(false);

        _logger.LogInformation("Symbol map written with {Count} entries", symbolMap.Count);
    }

    /// <inheritdoc/>
    public Task<ObfuscationResult> MergeAndObfuscateAsync(
        IEnumerable<string> inputPaths,
        string outputPath,
        ObfySettings settings,
        CancellationToken cancellationToken = default) =>
        MergeAndObfuscateAsync(inputPaths, outputPath, settings, ObfuscationRunOptions.Default, cancellationToken);

    /// <inheritdoc/>
    public async Task<ObfuscationResult> MergeAndObfuscateAsync(
        IEnumerable<string> inputPaths,
        string outputPath,
        ObfySettings settings,
        ObfuscationRunOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var inputList = inputPaths.ToList();

        if (inputList.Count < 2)
        {
            return ObfuscationResult.Failed("At least two assemblies are required for merging");
        }

        foreach (var input in inputList)
        {
            if (Path.GetExtension(input).Equals(".wasm", StringComparison.OrdinalIgnoreCase) ||
                WebcilContainer.HasWasmMagicInFile(input))
            {
                _logger.LogWarning("Assembly merge rejected: Webcil (.wasm) input is not supported by ILRepack");
                return ObfuscationResult.Failed(
                    $"Cannot merge Webcil (.wasm) assembly '{Path.GetFileName(input)}': ILRepack cannot merge WebAssembly (.wasm) files directly. " +
                    "Use single-file or closed-set obfuscation instead.");
            }
        }

        _logger.LogInformation("Starting merge-and-obfuscate of {Count} assemblies", inputList.Count);

        if (!SettingsPreparer.TryPrepare(settings, _logger, out var prepared, out var gatingWarnings, out var failure))
            return failure!;

        var cacheCheck = _cache.PrepareMerge(inputList, outputPath, prepared!, gatingWarnings, options);
        if (cacheCheck.HitResult is not null)
            return cacheCheck.HitResult;

        var protectedInput = await ProtectedInputGuard.FindProtectedInputAsync(
            inputList, prepared!.AssemblyMerge.ExcludePatterns, cancellationToken).ConfigureAwait(false);
        if (protectedInput is not null)
        {
            _logger.LogWarning("Merge input already contains Obfy runtime helper types; run refused");
            return ObfuscationResult.Failed(ProtectedInputGuard.Refusal(protectedInput));
        }

        // Create temp file for merged assembly
        var tempDir = Path.Combine(Path.GetTempPath(), "obfy_merge_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var tempMergedPath = Path.Combine(tempDir, Path.GetFileName(outputPath));

        try
        {
            // Merge assemblies
            var mergeResult = await _assemblyMerger.MergeAsync(
                inputList,
                tempMergedPath,
                prepared.AssemblyMerge,
                cancellationToken).ConfigureAwait(false);

            if (!mergeResult.Success)
            {
                _logger.LogError("Assembly merge failed");
                return ObfuscationResult.Failed($"Merge failed: {mergeResult.ErrorMessage}");
            }

            _logger.LogInformation(
                "Merged {Count} assemblies in {Duration:F2}s",
                mergeResult.MergedAssemblyCount,
                mergeResult.Duration.TotalSeconds);

            // Obfuscate the merged assembly with incremental disabled on the inner temp-file pass
            // so no bogus temp-path .obfycache is keyed or written.
            var innerSettings = prepared.Clone();
            innerSettings.Incremental.Enabled = false;
            var dependencySearchDirs = IncrementalCache.BuildMergeDependencySearchDirectories(
                inputList, prepared.AssemblyMerge);
            var mergedTarget = ObfuscationTarget.ForFile(tempMergedPath, outputPath, isDirectory: false);
            var mergeExcludeStems = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var path in inputList)
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                if (!string.IsNullOrWhiteSpace(stem))
                    mergeExcludeStems.Add(stem);
            }
            var mergedOutputStem = Path.GetFileNameWithoutExtension(outputPath);
            if (!string.IsNullOrWhiteSpace(mergedOutputStem))
                mergeExcludeStems.Add(mergedOutputStem);

            var outcome = await ObfuscatePreparedCoreAsync(
                tempMergedPath,
                outputPath,
                mergedTarget,
                isDirectory: false,
                innerSettings,
                gatingWarnings,
                ObfuscationRunOptions.Default,
                dependencySearchDirs,
                runtimeConfigSourcePath: inputList[0],
                mergeExcludeStems,
                cancellationToken).ConfigureAwait(false);
            var obfuscationResult = outcome.Result;

            // Add merge info to the result
            if (obfuscationResult.Success)
            {
                _logger.LogInformation(
                    "Successfully merged and obfuscated {Count} assemblies",
                    mergeResult.MergedAssemblyCount);

                var left = LeftOutOfMerge(inputList, mergeResult);
                if (left.Count > 0)
                {
                    obfuscationResult.Warnings.Add(
                        $"Not merged (excluded by assemblyMerge.excludePatterns): {string.Join(", ", left)}. " +
                        "They are not part of the output and must stay next to it.");
                }

                if (cacheCheck.CacheNote is not null)
                    obfuscationResult.Warnings.Add(cacheCheck.CacheNote);

                if (cacheCheck.CacheKey is not null)
                {
                    _cache.RecordMerge(
                        inputList,
                        outputPath,
                        cacheCheck.KeySettings!,
                        cacheCheck.CacheKey,
                        obfuscationResult,
                        gatingWarnings.Count,
                        outcome.PackingWarnings,
                        cacheCheck.CacheNote);
                }

                obfuscationResult = ObfuscationResult.Successful(
                    obfuscationResult.Statistics,
                    inputPath: inputList[0],
                    outputPath: obfuscationResult.OutputPath,
                    elapsedTime: obfuscationResult.ElapsedTime,
                    processingTimes: obfuscationResult.ProcessingTimes,
                    skippedItems: obfuscationResult.SkippedItems,
                    symbolMap: obfuscationResult.SymbolMap,
                    warnings: obfuscationResult.Warnings,
                    packedLauncherPath: obfuscationResult.PackedLauncherPath,
                    fromCache: obfuscationResult.FromCache,
                    privatePdbPath: obfuscationResult.PrivatePdbPath,
                    detectedFrameworks: obfuscationResult.DetectedFrameworks,
                    reflectionRisks: obfuscationResult.ReflectionRisks);
            }

            return obfuscationResult;
        }
        finally
        {
            // Cleanup temp directory
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Failed to clean up the merge temp directory ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    /// <summary>File names of the inputs the merger dropped (exclude patterns), so the result can say so.</summary>
    private static List<string> LeftOutOfMerge(List<string> inputs, AssemblyMergeResult merge)
    {
        if (merge.MergedAssemblyCount >= inputs.Count)
            return [];

        var merged = new HashSet<string>(merge.MergedAssemblies, StringComparer.OrdinalIgnoreCase);
        return inputs
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && !merged.Contains(name))
            .Select(name => name!)
            .ToList();
    }

    /// <inheritdoc/>
    public async Task<ClosedSetResult> ObfuscateClosedSetAsync(
        IReadOnlyList<ClosedSetInput> inputs,
        string outputDirectory,
        ObfySettings settings,
        bool forcePreservePublic = false,
        CancellationToken cancellationToken = default)
    {
        using var runScope = _scopeFactory.CreateScope();
        return await runScope.ClosedSetProcessor.ExecuteAsync(
            inputs,
            outputDirectory,
            settings,
            forcePreservePublic,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where a single file is written when the caller gives no output path: <c>{name}.obfuscated{ext}</c> beside it. The
    /// one rule the run writes by, so a caller can plan the output without running anything.
    /// </summary>
    public static string GenerateOutputPath(string inputPath)
    {
        var normalized = TrimTrailingDirectorySeparators(inputPath);
        var directory = Path.GetDirectoryName(normalized) ?? ".";
        var name = Path.GetFileNameWithoutExtension(normalized);
        var extension = Path.GetExtension(normalized);
        return Path.Combine(directory, $"{name}.obfuscated{extension}");
    }

    private static string TrimTrailingDirectorySeparators(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length > 0 ? trimmed : path;
    }

    private sealed class NonOwningRunScopeFactory(
        IObfuscationPipeline pipeline,
        IClosedSetProcessor closedSetProcessor) : IObfuscationRunScopeFactory
    {
        private readonly IObfuscationPipeline _pipeline =
            pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        private readonly IClosedSetProcessor _closedSetProcessor =
            closedSetProcessor ?? throw new ArgumentNullException(nameof(closedSetProcessor));

        public IObfuscationRunScope CreateScope() => new NonOwningRunScope(_pipeline, _closedSetProcessor);

        private sealed class NonOwningRunScope(
            IObfuscationPipeline pipeline,
            IClosedSetProcessor closedSetProcessor) : IObfuscationRunScope
        {
            public IObfuscationPipeline Pipeline { get; } = pipeline;
            public IClosedSetProcessor ClosedSetProcessor { get; } = closedSetProcessor;
            public void Dispose() { }
        }
    }
}
