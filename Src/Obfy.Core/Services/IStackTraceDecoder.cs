using Obfy.Core.Models;

namespace Obfy.Core.Services;

/// <summary>
/// Reconstructs original type, method, overload, parameter, and (optionally) source file/line names
/// from obfuscated .NET stack traces using one or more Obfy symbol maps.
/// </summary>
public interface IStackTraceDecoder
{
    /// <summary>
    /// Decodes <paramref name="stackTrace"/> using <paramref name="symbolMap"/> and optional Portable PDB files.
    /// </summary>
    StackTraceDecodeResult Decode(
        string stackTrace,
        IReadOnlyDictionary<string, string> symbolMap,
        IReadOnlyList<string>? pdbPaths = null);

    /// <summary>
    /// Loads and merges one or more Obfy symbol map JSON files (or directories containing map files).
    /// Supports both flat symbol maps (<c>{ "Type:...": "..." }</c>) and JSON obfuscation reports with a <c>symbolMap</c> property.
    /// </summary>
    Task<Dictionary<string, string>> LoadSymbolMapsAsync(
        IEnumerable<string> mapPaths,
        CancellationToken cancellationToken = default);
}
