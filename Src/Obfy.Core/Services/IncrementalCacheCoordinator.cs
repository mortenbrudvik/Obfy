using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Coordinates incremental cache key computation, hit validation and result construction,
/// invalidation prior to overwriting outputs, and post-save recording.
/// </summary>
internal sealed class IncrementalCacheCoordinator
{
    private readonly ILogger _logger;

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
    /// Said once per in-place run when incremental mode is on. Fixed text: it names no file.
    /// </summary>
    internal const string InPlaceCacheNote =
        "Incremental cache not used: the output replaces the input file. Write the output to a different path to use the cache.";

    internal readonly record struct PreparedCache(
        string? CacheKey,
        ObfySettings? KeySettings,
        string? CacheNote,
        ObfuscationResult? HitResult);

    public IncrementalCacheCoordinator(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PreparedCache PrepareSingleFile(
        string inputPath,
        string effectiveOutput,
        bool isDirectory,
        TargetType targetType,
        ObfySettings settings,
        IReadOnlyList<string> gatingWarnings,
        ObfuscationRunOptions options)
    {
        if (!settings.Incremental.Enabled)
            return default;

        if (isDirectory || targetType != TargetType.Assembly)
        {
            _logger.LogInformation("Incremental cache not used: the input is C# source");
            return new PreparedCache(null, null, ObfuscationWarnings.SourceCacheNote, null);
        }

        if (PathIdentity.SameFile(inputPath, effectiveOutput))
        {
            // The run replaces its own input. A key from the input could not match the file this run leaves behind,
            // and a stale cache that matches the file now on disk would "reuse" an unprotected input. No key, no
            // hit check, no cache file.
            _logger.LogInformation("Incremental cache not used: the output replaces the input");
            return new PreparedCache(null, null, InPlaceCacheNote, null);
        }

        var keySettings = settings.Clone();
        string? cacheKey = null;
        try
        {
            cacheKey = IncrementalCache.ComputeKey(inputPath, keySettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable input: the load below reports it. This run just does not use the cache.
            _logger.LogWarning("Incremental cache key could not be computed ({ExceptionType})", ex.GetType().Name);
        }

        if (cacheKey is null)
            return default;

        return TryReadOrDeclineHit(
            inputPath,
            effectiveOutput,
            settings,
            keySettings,
            cacheKey,
            gatingWarnings,
            options);
    }

    public PreparedCache PrepareMerge(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        ObfySettings settings,
        IReadOnlyList<string> gatingWarnings,
        ObfuscationRunOptions options)
    {
        if (!settings.Incremental.Enabled)
            return default;

        if (inputPaths.Any(p => PathIdentity.SameFile(p, outputPath)))
        {
            _logger.LogInformation("Incremental cache not used: the output replaces an input");
            return new PreparedCache(null, null, InPlaceCacheNote, null);
        }

        var keySettings = settings.Clone();
        string? cacheKey = null;
        try
        {
            cacheKey = IncrementalCache.ComputeMergeKey(inputPaths, keySettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Incremental cache key could not be computed ({ExceptionType})", ex.GetType().Name);
        }

        if (cacheKey is null)
            return default;

        return TryReadOrDeclineHit(
            inputPaths[0],
            outputPath,
            settings,
            keySettings,
            cacheKey,
            gatingWarnings,
            options);
    }

    public void InvalidateForAssemblySave(TargetType targetType, string effectiveOutput, List<string> warnings)
    {
        if (targetType == TargetType.Assembly)
            Invalidate(effectiveOutput, warnings);
    }

    public void Invalidate(string effectiveOutput, List<string> warnings)
    {
        if (!IncrementalCache.Invalidate(effectiveOutput))
        {
            warnings.Add(
                "A stale incremental cache file could not be removed: delete '"
                + IncrementalCache.CachePath(effectiveOutput) + "' before relying on the cache again.");
        }
    }

    public void RecordSingleFile(
        string inputPath,
        string output,
        ObfySettings keySettings,
        string cacheKey,
        PipelineContext context,
        int gatingWarningCount,
        int packingWarnings,
        string? cacheNote)
    {
        var runRecord = BuildCachedRun(
            context.Statistics,
            context.SymbolMap.Count,
            context.SkippedItems.Count,
            context.Warnings.Count,
            gatingWarningCount,
            packingWarnings,
            cacheNote);

        WriteIfInputsUnchanged(
            output,
            keySettings,
            cacheKey,
            runRecord,
            context.Warnings,
            () => IncrementalCache.ComputeKey(inputPath, keySettings),
            () => InputIsNowTheOutput(inputPath, output));
    }

    public void RecordMerge(
        IReadOnlyList<string> inputPaths,
        string output,
        ObfySettings keySettings,
        string cacheKey,
        ObfuscationResult obfuscationResult,
        int gatingWarningCount,
        int packingWarnings,
        string? cacheNote)
    {
        var runRecord = BuildCachedRun(
            obfuscationResult.Statistics,
            obfuscationResult.SymbolMap.Count,
            obfuscationResult.SkippedItems.Count,
            obfuscationResult.Warnings.Count,
            gatingWarningCount,
            packingWarnings,
            cacheNote);

        WriteIfInputsUnchanged(
            output,
            keySettings,
            cacheKey,
            runRecord,
            obfuscationResult.Warnings,
            () => IncrementalCache.ComputeMergeKey(inputPaths, keySettings),
            () => inputPaths.Any(p => InputIsNowTheOutput(p, output)));
    }

    private PreparedCache TryReadOrDeclineHit(
        string hitInputPath,
        string effectiveOutput,
        ObfySettings settings,
        ObfySettings keySettings,
        string cacheKey,
        IReadOnlyList<string> gatingWarnings,
        ObfuscationRunOptions options)
    {
        var cached = IncrementalCache.TryReadHit(effectiveOutput, keySettings, cacheKey);
        if (cached is null)
            return new PreparedCache(cacheKey, keySettings, CacheNote: null, HitResult: null);

        if (WhyNotReused(options, cached) is { } declined)
        {
            // The caller will read something a hit cannot give: the cache never stores the symbol map, the skipped
            // items or the warning texts, because they name the original types, members and resources. Do the
            // work again rather than hand back an empty list as if it were the result of this run.
            _logger.LogInformation("Incremental cache hit not used: the caller needs more than a hit holds");
            return new PreparedCache(cacheKey, keySettings, CacheNote: declined, HitResult: null);
        }

        _logger.LogInformation("Incremental cache hit");
        return new PreparedCache(
            cacheKey,
            keySettings,
            CacheNote: null,
            ReuseCachedOutput(hitInputPath, effectiveOutput, settings, gatingWarnings, cached));
    }

    private void WriteIfInputsUnchanged(
        string output,
        ObfySettings keySettings,
        string cacheKey,
        CachedRun run,
        List<string> warnings,
        Func<string?> recomputeKey,
        Func<bool> isInPlaceOutput)
    {
        string? current = null;
        try
        {
            current = recomputeKey();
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
                isInPlaceOutput()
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
    /// Numbers only. The warnings a hit derives again (profile gating, the lines packing adds, the cache
    /// note of this run) are not part of the count.
    /// </summary>
    private static CachedRun BuildCachedRun(
        ObfuscationStatistics statistics,
        int symbolMapCount,
        int skippedItemsCount,
        int totalWarningsCount,
        int gatingWarningCount,
        int packingWarnings,
        string? cacheNote) =>
        new(
            statistics,
            symbolMapCount,
            skippedItemsCount,
            Math.Max(
                0,
                totalWarningsCount - gatingWarningCount - packingWarnings
                    - (cacheNote is null ? 0 : 1)));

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
        string inputPath,
        string output,
        ObfySettings settings,
        IReadOnlyList<string> gatingWarnings,
        CachedRun cached)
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
    /// The sentence that says why a cache hit was not taken, or null when the hit can stand in for the run for this
    /// caller. A part a hit cannot supply only matters when the cached run had some of it: an empty list is exact.
    /// </summary>
    private static string? WhyNotReused(ObfuscationRunOptions options, CachedRun cached)
    {
        if (options.NeedsReport && (cached.SymbolMapEntries > 0 || cached.SkippedItems > 0 || cached.Warnings > 0))
            return ReportNeededNote;

        return options.NeedsSymbolMap && cached.SymbolMapEntries > 0 ? SymbolMapNeededNote : null;
    }
}
