using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Autofac;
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
    private readonly IObfuscationPipeline _pipeline;
    private readonly IAssemblyMerger _assemblyMerger;
    private readonly ILogger<ObfuscationService> _logger;
    private readonly IClosedSetProcessor _closedSetProcessor;
    private readonly ILifetimeScope? _lifetimeScope;

    public ObfuscationService(
        IAssemblyProcessor assemblyProcessor,
        ISourceProcessor sourceProcessor,
        IObfuscationPipeline pipeline,
        IAssemblyMerger assemblyMerger,
        ILogger<ObfuscationService> logger,
        IClosedSetProcessor closedSetProcessor,
        ILifetimeScope? lifetimeScope = null)
    {
        _assemblyProcessor = assemblyProcessor;
        _sourceProcessor = sourceProcessor;
        _pipeline = pipeline;
        _assemblyMerger = assemblyMerger;
        _logger = logger;
        _closedSetProcessor = closedSetProcessor;
        _lifetimeScope = lifetimeScope;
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
            cancellationToken);

    private async Task<ObfuscationResult> ObfuscateCoreAsync(
        string inputPath,
        string? outputPath,
        ObfySettings settings,
        ObfuscationRunOptions options,
        IReadOnlyList<string>? dependencySearchDirectories,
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

        var prepared = TryPrepareSettings(settings, out var settingsFailure);
        if (prepared is null)
            return settingsFailure!;

        settings = prepared;
        var gatingWarnings = ApplyRuntimeProfileGating(settings, target.TargetType);

        // One cache key per run, from the settings the pipeline will actually use (after profile gating) and
        // the input as it is before the run starts. The same key serves the hit check and the write.
        var effectiveOutput = outputPath ?? GenerateOutputPath(inputPath);
        string? cacheKey = null;
        ObfySettings? keySettings = null;
        string? cacheNote = null;
        if (settings.Incremental.Enabled && !isDirectory && target.TargetType == TargetType.Assembly &&
            PathIdentity.SameFile(inputPath, effectiveOutput))
        {
            // The run replaces its own input. A key from the input could not match the file this run leaves behind,
            // and a stale cache that matches the file now on disk would "reuse" an unprotected input. No key, no
            // hit check, no cache file.
            cacheNote = InPlaceCacheNote;
            _logger.LogInformation("Incremental cache not used: the output replaces the input");
        }
        else if (settings.Incremental.Enabled && !isDirectory && target.TargetType == TargetType.Assembly)
        {
            keySettings = settings.Clone();
            try
            {
                cacheKey = IncrementalCache.ComputeKey(inputPath, keySettings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable input: the load below reports it. This run just does not use the cache.
                _logger.LogWarning("Incremental cache key could not be computed ({ExceptionType})", ex.GetType().Name);
            }
        }
        else if (settings.Incremental.Enabled)
        {
            // A source file or a folder of them: the cache keys and fingerprints assemblies, so say it is not used.
            cacheNote = ObfuscationWarnings.SourceCacheNote;
            _logger.LogInformation("Incremental cache not used: the input is C# source");
        }

        if (cacheKey is not null)
        {
            var cached = IncrementalCache.TryReadHit(effectiveOutput, keySettings!, cacheKey);
            if (cached is not null && WhyNotReused(options, cached) is { } declined)
            {
                // The caller will read something a hit cannot give: the cache never stores the symbol map, the skipped
                // items or the warning texts, because they name the original types, members and resources. Do the
                // work again rather than hand back an empty list as if it were the result of this run.
                _logger.LogInformation("Incremental cache hit not used: the caller needs more than a hit holds");
                cacheNote = declined;
            }
            else if (cached is not null)
            {
                _logger.LogInformation("Incremental cache hit");
                return ReuseCachedOutput(inputPath, effectiveOutput, settings, gatingWarnings, cached);
            }
        }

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
            if (cacheNote is not null)
                context.Warnings.Add(cacheNote);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Failed to load input ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Failed to load input: {ex.Message}", ex);
        }

        if (target.TargetType == TargetType.Assembly &&
            context.Module is not null &&
            ProtectedInputGuard.ContainsInjectedHelpers(context.Module))
        {
            DisposeModule(context);
            _logger.LogWarning("Input already contains Obfy runtime helper types; run refused");
            return ObfuscationResult.Failed(ProtectedInputGuard.Refusal(inputPath));
        }

        ILifetimeScope? runScope = null;
        var pipeline = _pipeline;
        if (_lifetimeScope is not null)
        {
            runScope = _lifetimeScope.BeginLifetimeScope();
            pipeline = runScope.Resolve<IObfuscationPipeline>();
        }

        try
        {
            // Execute the pipeline
            var result = await pipeline.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                return result;
            }

            if (context.Statistics.TotalTransformations == 0)
                context.Warnings.Add(ObfuscationWarnings.NoTransformations);

            // Save the result
            try
            {
                if (target.TargetType == TargetType.Assembly && !IncrementalCache.Invalidate(effectiveOutput))
                {
                    context.Warnings.Add(
                        "A stale incremental cache file could not be removed: delete '"
                        + IncrementalCache.CachePath(effectiveOutput) + "' before relying on the cache again.");
                }

                switch (target.TargetType)
                {
                    case TargetType.Assembly:
                        await _assemblyProcessor.SaveAsync(context, effectiveOutput, cancellationToken).ConfigureAwait(false);
                        break;
                    case TargetType.SourceCode:
                        await _sourceProcessor.SaveAsync(context, effectiveOutput, cancellationToken).ConfigureAwait(false);
                        break;
                }

                _logger.LogInformation("Obfuscation completed; output written");

                if (settings.Packing.Enabled && target.TargetType != TargetType.Assembly)
                {
                    context.Warnings.Add(
                        "Packing skipped: it applies only to assemblies with an entry point, not source.");
                    _logger.LogWarning("Packing enabled but the target is {Type}", target.TargetType);
                }

                string? packedPath = null;
                var packingWarnings = 0;
                if (settings.Packing.Enabled && target.TargetType == TargetType.Assembly)
                {
                    try
                    {
                        var warningsBeforePacking = context.Warnings.Count;
                        packedPath = PackingApplicator.Pack(
                            effectiveOutput, settings, inputPath, context.Warnings);
                        packingWarnings = context.Warnings.Count - warningsBeforePacking;
                        _logger.LogInformation("Packed output written");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError("Packing failed ({ExceptionType})", ex.GetType().Name);
                        return ObfuscationResult.Failed($"Packing failed: {ex.Message}", ex);
                    }
                }

                if (cacheKey is not null)
                {
                    // Numbers only. The warnings a hit derives again (profile gating, the lines packing adds, the cache
                    // note of this run) are not part of the count.
                    var runRecord = new CachedRun(
                        context.Statistics,
                        context.SymbolMap.Count,
                        context.SkippedItems.Count,
                        Math.Max(
                            0,
                            context.Warnings.Count - gatingWarnings.Count - packingWarnings
                                - (cacheNote is null ? 0 : 1)));
                    WriteIncrementalCache(inputPath, effectiveOutput, keySettings!, cacheKey, runRecord, context.Warnings);
                }

                return ObfuscationResult.Successful(
                    context.Statistics,
                    inputPath: inputPath,
                    outputPath: effectiveOutput,
                    elapsedTime: result.ElapsedTime,
                    processingTimes: context.ProcessingTimes.ToList(),
                    skippedItems: context.SkippedItems.ToList(),
                    symbolMap: new Dictionary<string, string>(context.SymbolMap),
                    warnings: context.Warnings.ToList(),
                    packedLauncherPath: packedPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Failed to save obfuscated output ({ExceptionType})", ex.GetType().Name);
                return ObfuscationResult.Failed($"Failed to save output: {ex.Message}", ex);
            }
        }
        finally
        {
            runScope?.Dispose();
            // The loaded module holds native resources. SaveAsync disposes and nulls it on the
            // success path; dispose here too so a pipeline/write failure cannot leak it.
            DisposeModule(context);
        }
    }

    /// <summary>
    /// Clones the caller's settings (so ApplyLevel cannot mutate the UI's, a batch's or a shared config's
    /// object), applies a non-Custom level and validates. Custom is left alone: the CLI and the UI hand over
    /// explicit flags as Custom so a preset cannot overwrite them. Failures come back as a result.
    /// </summary>
    private ObfySettings? TryPrepareSettings(ObfySettings settings, out ObfuscationResult? failure)
    {
        try
        {
            var prepared = settings.Clone();
            if (prepared.Level != ObfuscationLevel.Custom)
                prepared.ApplyLevel();
            prepared.Validate();
            failure = null;
            return prepared;
        }
        catch (ValidationException ex)
        {
            _logger.LogError("Invalid obfuscation settings ({ExceptionType})", ex.GetType().Name);
            failure = ObfuscationResult.Failed($"Invalid settings: {ex.Message}", ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Could not prepare obfuscation settings ({ExceptionType})", ex.GetType().Name);
            failure = ObfuscationResult.Failed($"Invalid settings: {ex.Message}", ex);
            return null;
        }
    }

    /// <summary>
    /// Switches off what the runtime profile cannot support, on the working clone, before anything keys or
    /// runs on the settings. The warnings are fixed texts (no user data), so they are safe to log.
    /// </summary>
    private List<string> ApplyRuntimeProfileGating(ObfySettings settings, TargetType targetType)
    {
        var scratch = new PipelineContext { TargetType = targetType, Settings = settings };
        RuntimeProfileGating.Apply(settings, scratch);
        foreach (var warning in scratch.Warnings)
            _logger.LogWarning("{Warning}", warning);

        return scratch.Warnings;
    }

    /// <summary>
    /// Writes the cache for the key computed before the run. The output was built from the inputs as they were
    /// then, so the cache is written only if they are unchanged now.
    /// </summary>
    private void WriteIncrementalCache(
        string inputPath, string output, ObfySettings keySettings, string cacheKey, CachedRun run, List<string> warnings)
    {
        string? current = null;
        try
        {
            current = IncrementalCache.ComputeKey(inputPath, keySettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Incremental cache key could not be re-checked ({ExceptionType})", ex.GetType().Name);
        }

        if (!string.Equals(current, cacheKey, StringComparison.Ordinal))
        {
            // The input is not the file it was. Either something else rewrote it, or this run did: the output reached
            // the input through a spelling PathIdentity cannot see (a subst drive, an admin share), and the input is
            // now the output. Only the second is a run replacing its own input, and the note says so.
            warnings.Add(
                InputIsNowTheOutput(inputPath, output)
                    ? InPlaceCacheNote
                    : "Incremental cache not written: the input or one of its dependencies changed while the run was in progress.");
            return;
        }

        if (!IncrementalCache.TryWrite(output, cacheKey, run, keySettings.Packing))
        {
            _logger.LogWarning("Could not write the incremental cache");
            warnings.Add(
                "Incremental cache could not be written next to the output, so the next run will not be skipped.");
        }
    }

    /// <summary>
    /// True when the input file now holds exactly the bytes of the output this run wrote: the run replaced its own
    /// input. A file that cannot be read is not that.
    /// </summary>
    private static bool InputIsNowTheOutput(string inputPath, string output)
    {
        try
        {
            return FileFingerprint.Of(output).Matches(inputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The result of a cache hit: the output of the earlier run is the output of this one, and its statistics are
    /// the statistics. What the cache does not keep (symbol map, skipped items, warning text, timings) is empty, and
    /// the warnings say how much of it there was, so a hit never reads as a run that found nothing to report.
    /// </summary>
    private static ObfuscationResult ReuseCachedOutput(
        string inputPath, string output, ObfySettings settings, List<string> gatingWarnings, CachedRun cached)
    {
        var warnings = new List<string> { "Incremental: reused cached output" };
        warnings.AddRange(gatingWarnings);
        var packed = settings.Packing.Enabled ? PackingApplicator.DescribePacked(output, settings.Packing, warnings) : null;

        var cacheFile = Path.GetFileName(IncrementalCache.CachePath(output));
        if (cached.SkippedItems > 0)
        {
            warnings.Add(
                $"The run that produced this output skipped {cached.SkippedItems} item(s) and left them unobfuscated. " +
                $"The cache keeps no names, so they are not listed here. Delete '{cacheFile}' and run again to list them.");
        }

        if (cached.Warnings > 0)
        {
            warnings.Add(
                $"The run that produced this output raised {cached.Warnings} warning(s). " +
                $"The cache keeps no warning text, so they are not repeated here. Delete '{cacheFile}' and run again to see them.");
        }

        return ObfuscationResult.Successful(
            cached.Statistics,
            inputPath: inputPath,
            outputPath: output,
            warnings: warnings,
            packedLauncherPath: packed,
            fromCache: true);
    }

    /// <summary>
    /// Said when a cache hit was available but the caller reads the symbol map. Fixed text: it names no file.
    /// </summary>
    internal const string SymbolMapNeededNote =
        "Incremental cache not used for this run: the symbol map is needed and the cache does not store it " +
        "(it lists the original names), so the output was built again.";

    /// <summary>
    /// Said when a cache hit was available but the caller builds a report that the hit would make thinner than the
    /// run it describes. Fixed text: it names no file.
    /// </summary>
    internal const string ReportNeededNote =
        "Incremental cache not used for this run: the report is needed and the cache does not store the symbol map, " +
        "skipped items or warning texts it lists (they name your original types, members and resources), " +
        "so the output was built again.";

    /// <summary>
    /// The sentence that says why a cache hit was not taken, or null when the hit can stand in for the run for this
    /// caller. A part a hit cannot supply only matters when the cached run had some of it: an empty list is exact.
    /// </summary>
    private static string? WhyNotReused(ObfuscationRunOptions options, CachedRun cached)
    {
        if (options.NeedsReport && (cached.SymbolMapEntries > 0 || cached.SkippedItems > 0 || cached.Warnings > 0))
            return ReportNeededNote;

        return options.NeedsSymbolMap && cached.SymbolMapEntries > 0 ? SymbolMapNeededNote : null;
    }

    /// <summary>
    /// Said once per in-place run when incremental mode is on. Fixed text: it names no file.
    /// </summary>
    internal const string InPlaceCacheNote =
        "Incremental cache not used: the output replaces the input file. Write the output to a different path to use the cache.";

    private static void DisposeModule(PipelineContext context)
    {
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

        var prepared = TryPrepareSettings(settings, out var settingsFailure);
        if (prepared is null)
            return settingsFailure!;

        settings = prepared;
        var gatingWarnings = ApplyRuntimeProfileGating(settings, TargetType.SourceCode);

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

        ILifetimeScope? runScope = null;
        var pipeline = _pipeline;
        if (_lifetimeScope is not null)
        {
            runScope = _lifetimeScope.BeginLifetimeScope();
            pipeline = runScope.Resolve<IObfuscationPipeline>();
        }

        try
        {
            var result = await pipeline.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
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
                    warnings: context.Warnings.ToList());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Failed to save obfuscated source ({ExceptionType})", ex.GetType().Name);
                return ObfuscationResult.Failed($"Failed to save output: {ex.Message}", ex);
            }
        }
        finally
        {
            runScope?.Dispose();
            DisposeModule(context);
        }
    }

    private static bool IsCSharpFile(string path) =>
        Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsAssemblyFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public async Task WriteSymbolMapAsync(Dictionary<string, string> symbolMap, string outputPath)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        var json = JsonSerializer.Serialize(symbolMap, options);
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

        _logger.LogInformation("Starting merge-and-obfuscate of {Count} assemblies", inputList.Count);

        var prepared = TryPrepareSettings(settings, out var settingsFailure);
        if (prepared is null)
            return settingsFailure!;

        var gatedSettings = prepared.Clone();
        var gatingWarnings = ApplyRuntimeProfileGating(gatedSettings, TargetType.Assembly);

        string? mergeCacheKey = null;
        ObfySettings? keySettings = null;
        string? mergeCacheNote = null;
        if (gatedSettings.Incremental.Enabled && inputList.Any(p => PathIdentity.SameFile(p, outputPath)))
        {
            mergeCacheNote = InPlaceCacheNote;
            _logger.LogInformation("Incremental cache not used: the output replaces an input");
        }
        else if (gatedSettings.Incremental.Enabled)
        {
            keySettings = gatedSettings.Clone();
            try
            {
                mergeCacheKey = IncrementalCache.ComputeMergeKey(inputList, keySettings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Incremental cache key could not be computed ({ExceptionType})", ex.GetType().Name);
            }
        }

        if (mergeCacheKey is not null)
        {
            var cached = IncrementalCache.TryReadHit(outputPath, keySettings!, mergeCacheKey);
            if (cached is not null && WhyNotReused(options, cached) is { } declined)
            {
                _logger.LogInformation("Incremental cache hit not used: the caller needs more than a hit holds");
                mergeCacheNote = declined;
            }
            else if (cached is not null)
            {
                _logger.LogInformation("Incremental cache hit");
                return ReuseCachedOutput(inputList[0], outputPath, gatedSettings, gatingWarnings, cached);
            }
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

            var obfuscationResult = await ObfuscateCoreAsync(
                tempMergedPath,
                outputPath,
                innerSettings,
                ObfuscationRunOptions.Default,
                dependencySearchDirs,
                cancellationToken).ConfigureAwait(false);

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

                if (mergeCacheNote is not null)
                    obfuscationResult.Warnings.Add(mergeCacheNote);

                if (mergeCacheKey is not null)
                {
                    var packingWarnings = 0;
                    if (gatedSettings.Packing.Enabled && obfuscationResult.PackedLauncherPath is not null)
                    {
                        packingWarnings = gatedSettings.Packing.IsPortable
                            ? 1
                            : (string.Equals(Path.GetExtension(outputPath), ".dll", StringComparison.OrdinalIgnoreCase) ? 2 : 1);
                    }

                    var runRecord = new CachedRun(
                        obfuscationResult.Statistics,
                        obfuscationResult.SymbolMap.Count,
                        obfuscationResult.SkippedItems.Count,
                        Math.Max(
                            0,
                            obfuscationResult.Warnings.Count - gatingWarnings.Count - packingWarnings
                                - (mergeCacheNote is null ? 0 : 1)));
                    WriteMergeIncrementalCache(
                        inputList,
                        outputPath,
                        keySettings!,
                        mergeCacheKey,
                        runRecord,
                        obfuscationResult.Warnings);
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
                    fromCache: obfuscationResult.FromCache);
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
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to clean up the merge temp directory ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    private void WriteMergeIncrementalCache(
        IReadOnlyList<string> inputPaths,
        string output,
        ObfySettings keySettings,
        string cacheKey,
        CachedRun run,
        List<string> warnings)
    {
        string? current = null;
        try
        {
            current = IncrementalCache.ComputeMergeKey(inputPaths, keySettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Incremental cache key could not be re-checked ({ExceptionType})", ex.GetType().Name);
        }

        if (!string.Equals(current, cacheKey, StringComparison.Ordinal))
        {
            warnings.Add(
                inputPaths.Any(p => InputIsNowTheOutput(p, output))
                    ? InPlaceCacheNote
                    : "Incremental cache not written: the input or one of its dependencies changed while the run was in progress.");
            return;
        }

        if (!IncrementalCache.TryWrite(output, cacheKey, run, keySettings.Packing))
        {
            _logger.LogWarning("Could not write the incremental cache");
            warnings.Add(
                "Incremental cache could not be written next to the output, so the next run will not be skipped.");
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
        if (_lifetimeScope is null)
        {
            return await _closedSetProcessor.ExecuteAsync(
                inputs,
                outputDirectory,
                settings,
                forcePreservePublic,
                cancellationToken).ConfigureAwait(false);
        }

        using var runScope = _lifetimeScope.BeginLifetimeScope();
        var processor = runScope.Resolve<IClosedSetProcessor>();
        return await processor.ExecuteAsync(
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
}
