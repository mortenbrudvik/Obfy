using System.Reflection;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Services.Reporting;

/// <summary>
/// Default implementation of the report service.
/// </summary>
public class ReportService : IReportService
{
    private readonly ILogger<ReportService> _logger;
    private readonly IReadOnlyList<IReportGenerator> _generators;

    /// <summary>
    /// Creates a new report service.
    /// </summary>
    public ReportService(
        ILogger<ReportService> logger,
        IEnumerable<IReportGenerator> generators)
    {
        _logger = logger;
        _generators = generators.ToList();
    }

    public ReportService(
        ILogger<ReportService> logger,
        HtmlReportGenerator htmlGenerator,
        JsonReportGenerator jsonGenerator)
        : this(logger, new IReportGenerator[] { htmlGenerator, jsonGenerator })
    {
    }

    /// <inheritdoc/>
    public ObfuscationReport BuildReport(
        PipelineContext context,
        ObfuscationResult result,
        ObfySettings settings)
    {
        _logger.LogDebug("Building obfuscation report");

        var report = new ObfuscationReport
        {
            Metadata = BuildMetadata(result, settings),
            FileInfo = BuildFileInfo(context, result),
            Statistics = result.Statistics,
            SymbolSummary = BuildSymbolSummary(context, settings),
            SettingsUsed = BuildSettingsSummary(settings),
            Warnings = BuildWarnings(context, result, settings),
            ProcessingTimes = context.ProcessingTimes.ToList(),
            DetectedFrameworks = context.DetectedFrameworks.ToList(),
            ReflectionRisks = context.ReflectionRisks.ToList()
        };

        _logger.LogDebug("Report built with {WarningCount} warnings", report.Warnings.Count);

        return report;
    }

    /// <inheritdoc/>
    public ObfuscationReport BuildReport(
        ObfuscationResult result,
        ObfySettings settings)
    {
        _logger.LogDebug("Building obfuscation report from result");

        var report = new ObfuscationReport
        {
            Metadata = BuildMetadata(result, settings),
            FileInfo = BuildFileInfoFromResult(result),
            Statistics = result.Statistics,
            SymbolSummary = BuildSymbolSummaryFromResult(result, settings),
            SettingsUsed = BuildSettingsSummary(settings),
            Warnings = BuildWarningsFromResult(result, settings),
            ProcessingTimes = result.ProcessingTimes.ToList(),
            DetectedFrameworks = result.DetectedFrameworks.ToList(),
            ReflectionRisks = result.ReflectionRisks.ToList()
        };

        _logger.LogDebug("Report built with {WarningCount} warnings", report.Warnings.Count);

        return report;
    }

    /// <inheritdoc/>
    public ObfuscationReport BuildCombinedReport(IReadOnlyList<ObfuscationResult> results, ObfySettings settings)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 0)
            throw new ArgumentException("At least one result is required.", nameof(results));

        if (results.Count == 1)
            return BuildReport(results[0], settings);

        var reports = results.Select(result => BuildReport(result, settings)).ToList();
        var statistics = new ObfuscationStatistics();
        foreach (var report in reports)
            statistics.Merge(report.Statistics);

        var combinedSymbols = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenWarnings = new HashSet<string>(StringComparer.Ordinal);
        var uniqueRuntimeWarnings = new List<string>();
        var combinedSkipped = new List<SkippedItem>();
        foreach (var result in results)
        {
            foreach (var pair in result.SymbolMap)
                combinedSymbols[pair.Key] = pair.Value;

            foreach (var warning in result.Warnings)
            {
                if (seenWarnings.Add(warning))
                    uniqueRuntimeWarnings.Add(warning);
            }

            combinedSkipped.AddRange(result.SkippedItems);
        }

        var targetType = results.All(static r => DetectTargetType(r) == TargetType.SourceCode)
            ? TargetType.SourceCode
            : TargetType.Assembly;

        return new ObfuscationReport
        {
            Metadata = new ReportMetadata
            {
                ObfyVersion = reports[0].Metadata.ObfyVersion,
                GeneratedAt = reports[0].Metadata.GeneratedAt,
                Level = settings.Level,
                TotalElapsedTime = new TimeSpan(reports.Sum(report => report.Metadata.TotalElapsedTime.Ticks))
            },
            FileInfo = new FileInfoSection
            {
                InputPath = reports[0].FileInfo.InputPath,
                OutputPath = reports[0].FileInfo.OutputPath,
                InputSizeBytes = reports.Sum(static report => report.FileInfo.InputSizeBytes),
                OutputSizeBytes = reports.Sum(static report => report.FileInfo.OutputSizeBytes)
            },
            Files = reports.Select(report => report.FileInfo).ToList(),
            Statistics = statistics,
            SymbolSummary = BuildSymbolSummary(combinedSymbols.Keys, settings.SymbolRenaming.Mode),
            SettingsUsed = reports[0].SettingsUsed,
            Warnings = BuildWarningsCore(combinedSkipped, uniqueRuntimeWarnings, statistics, settings, targetType),
            ProcessingTimes = reports.SelectMany(report => report.ProcessingTimes).ToList(),
            DetectedFrameworks = MergeDetectedFrameworks(results),
            ReflectionRisks = results.SelectMany(static r => r.ReflectionRisks).ToList()
        };
    }

    private static List<DetectedFrameworkSummary> MergeDetectedFrameworks(IReadOnlyList<ObfuscationResult> results)
    {
        var merged = new Dictionary<string, (int Types, int Members, HashSet<string> Reasons)>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            foreach (var fw in result.DetectedFrameworks)
            {
                if (!merged.TryGetValue(fw.Framework, out var acc))
                    acc = (0, 0, new HashSet<string>(StringComparer.Ordinal));

                foreach (var reason in fw.Reasons)
                    acc.Reasons.Add(reason);

                merged[fw.Framework] = (acc.Types + fw.PreservedTypes, acc.Members + fw.PreservedMembers, acc.Reasons);
            }
        }

        return merged
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => new DetectedFrameworkSummary(
                kv.Key,
                kv.Value.Types,
                kv.Value.Members,
                kv.Value.Reasons.OrderBy(static r => r, StringComparer.Ordinal).ToList()))
            .ToList();
    }

    /// <inheritdoc/>
    public async Task GenerateReportAsync(
        ObfuscationReport report,
        string outputPath,
        ReportFormat format,
        CancellationToken cancellationToken = default)
    {
        var extension = GetFileExtension(format);
        var generator = _generators.FirstOrDefault(g =>
            string.Equals(g.FileExtension, extension, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unsupported report format: {format}", nameof(format));

        await generator.GenerateAsync(report, outputPath, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public string GetFileExtension(ReportFormat format) => format switch
    {
        ReportFormat.Html => ".html",
        ReportFormat.Json => ".json",
        ReportFormat.Sarif => ".sarif",
        ReportFormat.CycloneDxSbom => ".cdx.json",
        _ => ".txt"
    };

    private static ReportMetadata BuildMetadata(ObfuscationResult result, ObfySettings settings)
    {
        return new ReportMetadata
        {
            ObfyVersion = GetObfyVersion(),
            GeneratedAt = DateTime.UtcNow,
            Level = settings.Level,
            TotalElapsedTime = result.ElapsedTime
        };
    }

    private static string GetObfyVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "1.0.0";
    }

    private FileInfoSection BuildFileInfo(PipelineContext context, ObfuscationResult result)
    {
        var inputPath = context.InputPath ?? result.InputPath ?? string.Empty;
        var outputPath = context.OutputPath ?? result.OutputPath ?? string.Empty;
        var inputSize = result.InputPaths is { Count: > 0 }
            ? result.InputPaths.Sum(TryGetFileSize)
            : TryGetFileSize(inputPath);

        return new FileInfoSection
        {
            InputPath = inputPath,
            OutputPath = outputPath,
            InputSizeBytes = inputSize,
            OutputSizeBytes = TryGetFileSize(outputPath)
        };
    }

    /// <summary>
    /// Returns the size of the file at <paramref name="path"/>, or the total size of <c>.cs</c> files
    /// when <paramref name="path"/> is a directory, or 0 if it does not exist or cannot be read.
    /// File-access failures are logged at debug rather than silently swallowed.
    /// </summary>
    private long TryGetFileSize(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return 0;

            if (File.Exists(path))
                return new FileInfo(path).Length;

            if (Directory.Exists(path))
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                long total = 0;
                foreach (var file in Directory.EnumerateFiles(path, "*.cs", options))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        _logger.LogDebug("Could not read a file size for the report ({ExceptionType})", ex.GetType().Name);
                    }
                }
                return total;
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogDebug("Could not read a file size for the report ({ExceptionType})", ex.GetType().Name);
            return 0;
        }
    }

    private static SymbolMapSummary BuildSymbolSummary(PipelineContext context, ObfySettings settings) =>
        BuildSymbolSummary(context.SymbolMap.Keys, settings.SymbolRenaming.Mode);

    private static SymbolMapSummary BuildSymbolSummary(IEnumerable<string> keys, NamingMode mode)
    {
        var total = 0;
        var typeCount = 0;
        var methodCount = 0;
        var fieldCount = 0;
        var propertyCount = 0;
        var parameterCount = 0;
        var eventCount = 0;
        var namespaceCount = 0;

        foreach (var key in keys)
        {
            total++;
            if (key.StartsWith("Type:", StringComparison.Ordinal) ||
                key.StartsWith("NamedType:", StringComparison.Ordinal))
                typeCount++;
            else if (key.StartsWith("Method:", StringComparison.Ordinal))
                methodCount++;
            else if (key.StartsWith("Field:", StringComparison.Ordinal))
                fieldCount++;
            else if (key.StartsWith("Property:", StringComparison.Ordinal))
                propertyCount++;
            else if (key.StartsWith("Parameter:", StringComparison.Ordinal))
                parameterCount++;
            else if (key.StartsWith("Event:", StringComparison.Ordinal))
                eventCount++;
            else if (key.StartsWith("Namespace:", StringComparison.Ordinal))
                namespaceCount++;
        }

        return new SymbolMapSummary
        {
            TotalSymbolsRenamed = total,
            TypesRenamed = typeCount,
            MethodsRenamed = methodCount,
            FieldsRenamed = fieldCount,
            PropertiesRenamed = propertyCount,
            ParametersRenamed = parameterCount,
            EventsRenamed = eventCount,
            NamespacesRenamed = namespaceCount,
            NamingModeUsed = mode
        };
    }

    private static SettingsSummary BuildSettingsSummary(ObfySettings settings)
    {
        return new SettingsSummary
        {
            StringEncryptionEnabled = settings.StringEncryption.Enabled,
            ConstantEncryptionEnabled = settings.ConstantEncryption.Enabled,
            ResourceEncryptionEnabled = settings.ResourceEncryption.Enabled,
            ControlFlowEnabled = settings.ControlFlow.Enabled,
            SymbolRenamingEnabled = settings.SymbolRenaming.Enabled,
            AntiDebugEnabled = settings.Protection.AntiDebug,
            AntiTamperEnabled = settings.Protection.AntiTamper.Enabled,
            AntiDumpEnabled = settings.Protection.AntiDump,
            AntiDecompilerEnabled = settings.Protection.AntiDecompiler.Enabled,
            ReferenceProxyEnabled = settings.Protection.ReferenceProxy,
            MethodEncryptionEnabled = settings.Protection.MethodEncryption,
            DependencyEmbeddingEnabled = settings.DependencyEmbedding.Enabled,
            VirtualizationEnabled = settings.Virtualization.Enabled,
            PackingEnabled = settings.Packing.Enabled,
            SigningEnabled = settings.Signing.Enabled,
            WatermarkEnabled = settings.Watermark.Enabled,
            MetadataRemovalEnabled = settings.Metadata.RemoveDebugInfo
                || settings.Metadata.RemoveAttributes
                || settings.Metadata.StripDocumentation
                || settings.Metadata.StripAssemblyMetadata
                || settings.Metadata.StripParameterNames
                || settings.Metadata.PruneUnusedMetadata
                || settings.Metadata.StripNullabilityAttributes,
            PreservePublicApi = settings.SymbolRenaming.PreservePublicApi
        };
    }

    private static List<ReportWarning> BuildWarnings(
        PipelineContext context,
        ObfuscationResult result,
        ObfySettings settings) =>
        BuildWarningsCore(context.SkippedItems, context.Warnings, result.Statistics, settings, context.TargetType);

    private static List<ReportWarning> BuildWarningsCore(
        IReadOnlyList<SkippedItem> skippedItems,
        IEnumerable<string> runtimeWarnings,
        ObfuscationStatistics statistics,
        ObfySettings settings,
        TargetType targetType = TargetType.Assembly)
    {
        var warnings = new List<ReportWarning>();
        var isAssemblyTarget = targetType == TargetType.Assembly;

        // Check for skipped items
        if (skippedItems.Count > 0)
        {
            var groupedSkips = skippedItems
                .GroupBy(s => s.Reason)
                .OrderByDescending(g => g.Count());

            foreach (var group in groupedSkips)
            {
                var examples = string.Join(", ", group.Take(3).Select(i => i.ItemName));
                if (group.Count() > 3)
                {
                    examples += $", ... (+{group.Count() - 3} more)";
                }

                warnings.Add(new ReportWarning
                {
                    Severity = WarningSeverity.Info,
                    Category = WarningCategory.SkippedItem,
                    Message = $"{group.Count()} items skipped: {FormatSkipReason(group.Key)}",
                    RelatedItem = group.Key.ToString(),
                    Details = examples
                });
            }
        }

        AddRuntimeWarnings(warnings, runtimeWarnings);

        // Check for unused settings
        if (settings.StringEncryption.Enabled && statistics.StringsEncrypted == 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.UnusedSetting,
                Message = "String encryption was enabled but no strings were encrypted",
                RelatedItem = "StringEncryption",
                Details = "The assembly may not contain string literals, or they may all be below the minimum length threshold."
            });
        }

        if (isAssemblyTarget && settings.ConstantEncryption.Enabled && statistics.ConstantsEncrypted == 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.UnusedSetting,
                Message = "Constant encryption was enabled but no constants were encrypted",
                RelatedItem = "ConstantEncryption",
                Details = "Constants may be below the threshold or the assembly may not contain numeric literals."
            });
        }

        if (isAssemblyTarget && settings.ResourceEncryption.Enabled && statistics.ResourcesEncrypted == 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.UnusedSetting,
                Message = "Resource encryption was enabled but no resources were encrypted",
                RelatedItem = "ResourceEncryption",
                Details = "The assembly may not contain embedded resources, or they may all be excluded by patterns."
            });
        }

        if (settings.ControlFlow.Enabled && statistics.MethodsControlFlowObfuscated == 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.UnusedSetting,
                Message = "Control flow obfuscation was enabled but no methods were obfuscated",
                RelatedItem = "ControlFlow",
                Details = "Methods may be too simple, contain exception handlers, or be excluded."
            });
        }

        if (isAssemblyTarget && settings.Protection.MethodEncryption && statistics.MethodsEncrypted == 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.UnusedSetting,
                Message = "Method encryption was enabled but no methods were encrypted",
                RelatedItem = "MethodEncryption",
                Details = "Methods may be generic, too short, runtime helpers, or otherwise ineligible."
            });
        }

        if (isAssemblyTarget && settings.DependencyEmbedding.Enabled && statistics.AssembliesEmbedded == 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.UnusedSetting,
                Message = "Dependency embedding was enabled but no assemblies were packed",
                RelatedItem = "DependencyEmbedding",
                Details = "Referenced DLLs must sit next to the input as '{Name}.dll'; framework assemblies are not embedded."
            });
        }

        if (settings.SymbolRenaming.Enabled
            && statistics.TypesRenamed == 0
            && statistics.MethodsRenamed == 0
            && statistics.FieldsRenamed == 0
            && statistics.PropertiesRenamed == 0
            && statistics.ParametersRenamed == 0
            && statistics.EventsRenamed == 0
            && statistics.NamespacesRenamed == 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.UnusedSetting,
                Message = "Symbol renaming was enabled but no symbols were renamed",
                RelatedItem = "SymbolRenaming",
                Details = "All symbols may be preserved due to exclusion rules or public API preservation."
            });
        }

        // Check for public API changes
        if (settings.SymbolRenaming.Enabled && !settings.SymbolRenaming.PreservePublicApi &&
            statistics.TypesRenamed > 0)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Important,
                Category = WarningCategory.PublicApiChange,
                Message = "Public API names may have been changed",
                RelatedItem = "PreservePublicApi",
                Details = "If this assembly is consumed by other projects, consider enabling 'Preserve Public API' to maintain compatibility."
            });
        }

        return warnings;
    }

    private static void AddRuntimeWarnings(List<ReportWarning> warnings, IEnumerable<string> runtimeWarnings)
    {
        foreach (var warning in runtimeWarnings)
        {
            warnings.Add(new ReportWarning
            {
                Severity = WarningSeverity.Warning,
                Category = WarningCategory.ProtectionIneffective,
                Message = warning
            });
        }
    }

    private static string FormatSkipReason(SkipReason reason) => reason switch
    {
        SkipReason.StringTooShort => "string too short",
        SkipReason.ConstantBelowThreshold => "constant below threshold",
        SkipReason.CommonFloatValue => "common float/double value",
        SkipReason.ExcludedByRule => "excluded by rule",
        SkipReason.PreservedPublicApi => "preserved public API",
        SkipReason.CompilerGenerated => "compiler-generated",
        SkipReason.UnsupportedConstruct => "unsupported construct",
        SkipReason.ResourceExcluded => "resource excluded by pattern",
        SkipReason.GenericMethod => "generic method (IL encryption)",
        _ => reason.ToString()
    };

    private FileInfoSection BuildFileInfoFromResult(ObfuscationResult result)
    {
        var inputPath = result.InputPath ?? string.Empty;
        var outputPath = result.OutputPath ?? string.Empty;

        var inputSize = result.InputPaths is { Count: > 0 }
            ? result.InputPaths.Sum(TryGetFileSize)
            : TryGetFileSize(inputPath);
        var outputSize = TryGetFileSize(outputPath);

        return new FileInfoSection
        {
            InputPath = inputPath,
            OutputPath = outputPath,
            InputSizeBytes = inputSize,
            OutputSizeBytes = outputSize
        };
    }

    private static SymbolMapSummary BuildSymbolSummaryFromResult(ObfuscationResult result, ObfySettings settings) =>
        BuildSymbolSummary(result.SymbolMap.Keys, settings.SymbolRenaming.Mode);

    private static List<ReportWarning> BuildWarningsFromResult(
        ObfuscationResult result,
        ObfySettings settings) =>
        BuildWarningsCore(result.SkippedItems, result.Warnings, result.Statistics, settings, DetectTargetType(result));

    private static TargetType DetectTargetType(ObfuscationResult result)
    {
        if (result.InputPaths is { Count: > 0 } && result.InputPaths.All(IsSourcePath))
            return TargetType.SourceCode;

        if (IsSourcePath(result.InputPath) || IsSourcePath(result.OutputPath))
            return TargetType.SourceCode;

        return TargetType.Assembly;
    }

    private static bool IsSourcePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var ext = Path.GetExtension(path);
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
            return true;

        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        return Directory.Exists(path);
    }
}
