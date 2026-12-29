using dnlib.DotNet;
using Obfy.Core.Models;

namespace Obfy.Core.Services;

/// <summary>
/// Pre-flight static IL analyzer that reports auto-detected framework preservations and
/// remaining reflection / serialization / binding compatibility risks before obfuscation.
/// </summary>
public interface IReflectionRiskAnalyzer
{
    /// <summary>
    /// Analyzes an already-loaded module using <paramref name="settings"/>.
    /// </summary>
    AssemblyAnalysisResult AnalyzeModule(ModuleDef module, ObfySettings settings, string? assemblyPath = null);

    /// <summary>
    /// Loads an assembly (PE or Webcil <c>.wasm</c>) from disk and runs pre-flight analysis.
    /// </summary>
    Task<AssemblyAnalysisResult> AnalyzeFileAsync(
        string assemblyPath,
        ObfySettings settings,
        CancellationToken cancellationToken = default);
}
