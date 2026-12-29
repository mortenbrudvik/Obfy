namespace Obfy.Core.Models;

/// <summary>
/// Severity of a pre-flight reflection / compatibility risk finding.
/// </summary>
public enum ReflectionRiskSeverity
{
    /// <summary>Informational note (unlikely to break, worth reviewing under aggressive settings).</summary>
    Info,

    /// <summary>Medium risk: dynamic or convention-based lookup that may break if target symbols are renamed.</summary>
    Medium,

    /// <summary>High risk: direct string/dynamic binding to an un-excluded symbol in this assembly.</summary>
    High
}

/// <summary>
/// A single pre-flight compatibility risk detected by static IL analysis.
/// </summary>
public sealed record ReflectionRiskFinding(
    ReflectionRiskSeverity Severity,
    string Category,
    string Location,
    string Pattern,
    string? TargetSymbol,
    string Message,
    string? SuggestedExclusionKind = null,
    string? SuggestedExclusionPattern = null);

/// <summary>
/// Summary of symbols automatically preserved (rename-only) for a detected .NET framework.
/// </summary>
public sealed record DetectedFrameworkSummary(
    string Framework,
    int PreservedTypes,
    int PreservedMembers,
    IReadOnlyList<string> Reasons);

/// <summary>
/// Pre-flight analysis result for a single assembly: detected frameworks and remaining reflection risks.
/// </summary>
public sealed record AssemblyAnalysisResult(
    string AssemblyPath,
    IReadOnlyList<DetectedFrameworkSummary> DetectedFrameworks,
    IReadOnlyList<ReflectionRiskFinding> Risks,
    int TotalTypes,
    int TotalMethods);
