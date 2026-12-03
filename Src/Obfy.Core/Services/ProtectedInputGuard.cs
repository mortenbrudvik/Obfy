using dnlib.DotNet;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Spots an assembly that already carries Obfy's injected runtime helpers (<c>Obfy.Runtime.*</c>).
/// Every injector adds a hard-coded-name helper type unconditionally, so a second run would duplicate
/// those types and, for resource strings, encrypt twice, which corrupts values at runtime. The guard stops
/// the run before anything is written.
/// Benign metadata attributes (<c>Obfy.Runtime.WatermarkAttribute</c>) are ignored so re-obfuscating a
/// watermarked assembly triggers watermark replacement rather than failing.
/// Helper types that symbol renaming already renamed away are not recognisable and do not collide with the
/// next run's hard-coded names. The repo's own self-obfuscation inputs (obfy, Obfy.Core, Settings.Core,
/// Logging.Core) define no <c>Obfy.Runtime</c> types: Obfy.VmRuntime travels as an embedded resource.
/// </summary>
internal static class ProtectedInputGuard
{
    public static bool ContainsInjectedHelpers(ModuleDef module) =>
        module.GetTypes().Any(IsBlockingRuntimeHelper);

    /// <summary>
    /// Scans non-excluded input files before merging and returns the path of the first input that
    /// contains blocking <c>Obfy.Runtime</c> helpers, or <c>null</c> when none do. Missing or unreadable
    /// files are left for the merger to report.
    /// </summary>
    public static async Task<string?> FindProtectedInputAsync(
        IReadOnlyList<string> inputPaths,
        IReadOnlyList<string> excludePatterns,
        CancellationToken cancellationToken)
    {
        foreach (var path in inputPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AssemblyMerger.IsExcluded(path, excludePatterns) || !File.Exists(path))
                continue;

            try
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                using var module = ModuleDefMD.Load(bytes);
                if (ContainsInjectedHelpers(module))
                    return path;
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Unreadable or invalid PEs are handled by AssemblyMerger.
            }
        }

        return null;
    }

    private static bool IsBlockingRuntimeHelper(TypeDef type) =>
        RuntimeInjection.IsRuntimeHelperFamily(type) && !IsBenignWatermarkAttribute(type);

    private static bool IsBenignWatermarkAttribute(TypeDef type) =>
        type.DeclaringType is null &&
        !type.HasNestedTypes &&
        string.Equals(type.BaseType?.FullName, "System.Attribute", StringComparison.Ordinal) &&
        string.Equals(
            type.Namespace?.String ?? string.Empty,
            ObfuscatorHelpers.PinnedAttributeNames.WatermarkNamespace,
            StringComparison.Ordinal) &&
        string.Equals(
            type.Name?.String ?? string.Empty,
            ObfuscatorHelpers.PinnedAttributeNames.Watermark,
            StringComparison.Ordinal);

    /// <summary>The user-facing refusal. It names the file, never the full path.</summary>
    public static string Refusal(string inputPath) =>
        $"'{Path.GetFileName(inputPath)}' is already protected: it contains Obfy runtime helper types " +
        "(Obfy.Runtime.*). Running Obfy on its own output would inject them twice and can corrupt the result. " +
        "Protect the original build instead.";
}
