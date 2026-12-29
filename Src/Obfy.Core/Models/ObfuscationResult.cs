namespace Obfy.Core.Models;

/// <summary>
/// Represents the result of an obfuscation operation.
/// </summary>
public class ObfuscationResult
{
    /// <summary>
    /// Gets whether the obfuscation was successful.
    /// </summary>
    public bool Success { get; private init; }

    /// <summary>
    /// Gets the error message if the obfuscation failed.
    /// </summary>
    public string? ErrorMessage { get; private init; }

    /// <summary>
    /// Gets the exception that caused the failure, if any.
    /// </summary>
    public Exception? Exception { get; private init; }

    /// <summary>
    /// Gets the statistics from the obfuscation process.
    /// </summary>
    public ObfuscationStatistics Statistics { get; private init; } = new();

    /// <summary>
    /// Gets the input file path.
    /// </summary>
    public string? InputPath { get; private init; }

    /// <summary>
    /// Gets the input file paths for multi-file runs such as
    /// <see cref="Services.IObfuscationService.ObfuscateSourcesAsync"/>; empty for single-input runs.
    /// </summary>
    public IReadOnlyList<string> InputPaths { get; private init; } = [];

    /// <summary>
    /// Gets the output file path.
    /// </summary>
    public string? OutputPath { get; private init; }

    /// <summary>
    /// Gets the elapsed time for the obfuscation.
    /// </summary>
    public TimeSpan ElapsedTime { get; private init; }

    /// <summary>
    /// Gets the processing times for each obfuscator (for reporting).
    /// </summary>
    public List<ProcessingTimeEntry> ProcessingTimes { get; private init; } = new();

    /// <summary>
    /// Gets the items skipped during obfuscation (for reporting).
    /// </summary>
    public List<SkippedItem> SkippedItems { get; private init; } = new();

    /// <summary>
    /// Gets the symbol map of renamed symbols (for reporting).
    /// </summary>
    public Dictionary<string, string> SymbolMap { get; private init; } = new();

    /// <summary>
    /// Gets non-fatal warnings raised during obfuscation (e.g. a protection that could not take
    /// effect for a given deployment model). Surfaced in CLI/UI output and in exported reports.
    /// </summary>
    public List<string> Warnings { get; private init; } = new();

    /// <summary>
    /// Frameworks automatically detected and preserved (rename-only) during symbol renaming.
    /// </summary>
    public List<DetectedFrameworkSummary> DetectedFrameworks { get; private init; } = new();

    /// <summary>
    /// Pre-flight reflection / compatibility risks surfaced for the input assembly.
    /// </summary>
    public List<ReflectionRiskFinding> ReflectionRisks { get; private init; } = new();

    /// <summary>
    /// Path of the native host (win-x64) or the managed launcher (portable) written when packing succeeded.
    /// </summary>
    public string? PackedLauncherPath { get; private init; }

    /// <summary>
    /// Path of the remapped private Portable PDB written when <see cref="MetadataSettings.EmitPrivatePdb"/>
    /// is enabled and a sibling input PDB was present.
    /// </summary>
    public string? PrivatePdbPath { get; private init; }

    /// <summary>
    /// True when no run produced this result: the incremental cache found the output of an earlier run for the same
    /// Obfy build, input and settings and reused it. <see cref="Statistics"/> are then the numbers of the run that
    /// wrote the output. <see cref="SymbolMap"/>, <see cref="SkippedItems"/> and <see cref="ProcessingTimes"/> are
    /// empty because the cache never stores names (<see cref="Warnings"/> says what was not kept), and
    /// <see cref="ElapsedTime"/> is zero.
    /// </summary>
    public bool FromCache { get; private init; }

    private ObfuscationResult()
    {
    }

    /// <summary>
    /// Creates a successful result.
    /// </summary>
    public static ObfuscationResult Successful(
        ObfuscationStatistics statistics,
        string? inputPath = null,
        string? outputPath = null,
        TimeSpan? elapsedTime = null,
        List<ProcessingTimeEntry>? processingTimes = null,
        List<SkippedItem>? skippedItems = null,
        Dictionary<string, string>? symbolMap = null,
        List<string>? warnings = null,
        string? packedLauncherPath = null,
        bool fromCache = false,
        IReadOnlyList<string>? inputPaths = null,
        string? privatePdbPath = null,
        List<DetectedFrameworkSummary>? detectedFrameworks = null,
        List<ReflectionRiskFinding>? reflectionRisks = null)
    {
        return new ObfuscationResult
        {
            Success = true,
            Statistics = statistics,
            InputPath = inputPath,
            InputPaths = inputPaths ?? [],
            OutputPath = outputPath,
            ElapsedTime = elapsedTime ?? TimeSpan.Zero,
            ProcessingTimes = processingTimes ?? new(),
            SkippedItems = skippedItems ?? new(),
            SymbolMap = symbolMap ?? new(),
            Warnings = warnings ?? new(),
            DetectedFrameworks = detectedFrameworks ?? new(),
            ReflectionRisks = reflectionRisks ?? new(),
            PackedLauncherPath = packedLauncherPath,
            PrivatePdbPath = privatePdbPath,
            FromCache = fromCache
        };
    }

    /// <summary>
    /// Creates a failed result.
    /// </summary>
    public static ObfuscationResult Failed(string errorMessage, Exception? exception = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
        return new ObfuscationResult
        {
            Success = false,
            ErrorMessage = errorMessage,
            Exception = exception
        };
    }
}

/// <summary>
/// Statistics collected during the obfuscation process.
/// </summary>
public class ObfuscationStatistics
{
    /// <summary>
    /// Number of strings encrypted.
    /// </summary>
    public int StringsEncrypted { get; set; }

    /// <summary>
    /// Number of types renamed.
    /// </summary>
    public int TypesRenamed { get; set; }

    /// <summary>
    /// Number of methods renamed.
    /// </summary>
    public int MethodsRenamed { get; set; }

    /// <summary>
    /// Number of fields renamed.
    /// </summary>
    public int FieldsRenamed { get; set; }

    /// <summary>
    /// Number of properties renamed.
    /// </summary>
    public int PropertiesRenamed { get; set; }

    /// <summary>
    /// Number of parameters renamed.
    /// </summary>
    public int ParametersRenamed { get; set; }

    /// <summary>
    /// Number of events renamed.
    /// </summary>
    public int EventsRenamed { get; set; }

    /// <summary>
    /// Number of namespaces renamed.
    /// </summary>
    public int NamespacesRenamed { get; set; }

    /// <summary>
    /// Number of methods with obfuscated control flow.
    /// </summary>
    public int MethodsControlFlowObfuscated { get; set; }

    /// <summary>
    /// Number of protection features applied.
    /// </summary>
    public int ProtectionsApplied { get; set; }

    /// <summary>
    /// Number of method bodies prepared for PE IL encryption.
    /// </summary>
    public int MethodsEncrypted { get; set; }

    /// <summary>
    /// Number of metadata items removed.
    /// </summary>
    public int MetadataItemsRemoved { get; set; }

    /// <summary>
    /// Number of resources encrypted.
    /// </summary>
    public int ResourcesEncrypted { get; set; }

    /// <summary>
    /// Number of numeric constants encrypted.
    /// </summary>
    public int ConstantsEncrypted { get; set; }

    /// <summary>
    /// Number of referenced assemblies packed as embedded resources.
    /// </summary>
    public int AssembliesEmbedded { get; set; }

    /// <summary>
    /// Total number of transformations applied.
    /// </summary>
    public int TotalTransformations =>
        StringsEncrypted +
        ConstantsEncrypted +
        TypesRenamed +
        MethodsRenamed +
        FieldsRenamed +
        PropertiesRenamed +
        ParametersRenamed +
        EventsRenamed +
        NamespacesRenamed +
        MethodsControlFlowObfuscated +
        ProtectionsApplied +
        MethodsEncrypted +
        MetadataItemsRemoved +
        ResourcesEncrypted +
        AssembliesEmbedded;

    /// <summary>
    /// Merges another statistics instance into this one.
    /// </summary>
    public void Merge(ObfuscationStatistics other)
    {
        StringsEncrypted += other.StringsEncrypted;
        ConstantsEncrypted += other.ConstantsEncrypted;
        TypesRenamed += other.TypesRenamed;
        MethodsRenamed += other.MethodsRenamed;
        FieldsRenamed += other.FieldsRenamed;
        PropertiesRenamed += other.PropertiesRenamed;
        ParametersRenamed += other.ParametersRenamed;
        EventsRenamed += other.EventsRenamed;
        NamespacesRenamed += other.NamespacesRenamed;
        MethodsControlFlowObfuscated += other.MethodsControlFlowObfuscated;
        ProtectionsApplied += other.ProtectionsApplied;
        MethodsEncrypted += other.MethodsEncrypted;
        MetadataItemsRemoved += other.MetadataItemsRemoved;
        ResourcesEncrypted += other.ResourcesEncrypted;
        AssembliesEmbedded += other.AssembliesEmbedded;
    }
}
