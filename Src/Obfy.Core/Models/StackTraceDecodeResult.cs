namespace Obfy.Core.Models;

/// <summary>
/// Resolution status of a single parsed stack frame during de-obfuscation.
/// </summary>
public enum StackFrameMatchKind
{
    /// <summary>The frame was unambiguously resolved using the symbol map (and optional PDB).</summary>
    Resolved,

    /// <summary>Multiple original methods matched the obfuscated name and arity (e.g. overload induction without matching parameter types).</summary>
    Ambiguous,

    /// <summary>Neither the type nor method appeared in the symbol map (e.g. framework/BCL frame); preserved verbatim.</summary>
    Unmapped
}

/// <summary>
/// Diagnostic record for one stack frame encountered while decoding a stack trace.
/// </summary>
public sealed record DecodedStackFrame(
    int LineNumber,
    string OriginalLine,
    string DecodedLine,
    StackFrameMatchKind Status,
    string? OriginalType,
    string? OriginalMethod,
    string? SourceFile,
    int? SourceLine,
    IReadOnlyList<string> Candidates);

/// <summary>
/// Result of de-obfuscating a .NET stack trace with one or more Obfy symbol maps (and optional Portable PDBs).
/// </summary>
public sealed record StackTraceDecodeResult(
    string DecodedText,
    IReadOnlyList<DecodedStackFrame> Frames,
    int TotalFrames,
    int ResolvedFrames,
    int AmbiguousFrames,
    int UnmappedFrames);
