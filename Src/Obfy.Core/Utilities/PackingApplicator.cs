using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Shared post-save packing for <c>ObfuscationService</c> and closed-set commits. Only <see cref="SidecarPaths"/> is public,
/// so a caller can name the files packing writes beside an output (the CLI's <c>--map</c> and <c>--report</c> guard does).
/// </summary>
public static class PackingApplicator
{
    internal const string DllExtensionWarning =
        "Packing a .dll writes a native PE with a .dll extension; leftover apphost EXEs will not load it. Prefer packing the entry-point .exe, or rename the packed file to .exe.";

    internal static string Pack(
        string assemblyPath,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        ICollection<string> warnings) =>
        Pack(assemblyPath, settings, runtimeConfigSourcePath, warnings, out _);

    internal static string Pack(
        string assemblyPath,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        ICollection<string> warnings,
        out int emittedWarnings,
        string? reportedAssemblyPath = null,
        MethodEncryptionMetadata? methodEncryption = null) =>
        Pack(
            assemblyPath,
            settings,
            runtimeConfigSourcePath,
            warnings,
            out emittedWarnings,
            reportedAssemblyPath,
            methodEncryption,
            deferRuntimeStaging: false,
            out _);

    internal static string Pack(
        string assemblyPath,
        ObfySettings settings,
        string runtimeConfigSourcePath,
        ICollection<string> warnings,
        out int emittedWarnings,
        string? reportedAssemblyPath,
        MethodEncryptionMetadata? methodEncryption,
        bool deferRuntimeStaging,
        out NativePacker.SelfContainedRuntimeInfo? deferredRuntime,
        MethodEncryptionBuildParams? methodEncryptionParams = null,
        byte[]? hostDigestMarker = null,
        IReadOnlyCollection<string>? runtimeExcludeStems = null,
        NativeVmPayload? nativeVmPayload = null)
    {
        deferredRuntime = null;
        var effectiveMethodCryptParams = methodEncryptionParams ?? methodEncryption?.BuildParams;
        string packed;
        if (settings.Packing.IsPortable)
        {
            var signingKey = AssemblySigner.TryLoadKey(settings.Signing);
            packed = ManagedLauncherPacker.Pack(assemblyPath, runtimeConfigSourcePath, signingKey, effectiveMethodCryptParams);
        }
        else
        {
            var outputDir = reportedAssemblyPath is not null
                ? Path.GetDirectoryName(Path.GetFullPath(reportedAssemblyPath))
                : null;
            packed = NativePacker.Pack(
                assemblyPath,
                settings,
                runtimeConfigSourcePath,
                methodEncryption,
                outputDir,
                deferRuntimeStaging,
                out deferredRuntime,
                effectiveMethodCryptParams,
                hostDigestMarker,
                runtimeExcludeStems,
                nativeVmPayload);
        }

        var reportAssembly = reportedAssemblyPath ?? assemblyPath;
        var reportPacked = reportedAssemblyPath is null
            ? packed
            : (settings.Packing.IsPortable
                ? ManagedLauncherPacker.LauncherPathFor(reportAssembly)
                : NativePacker.OutputPathFor(reportAssembly, settings.Packing.Rid));

        emittedWarnings = AddPackedWarnings(reportAssembly, settings.Packing, reportPacked, warnings);
        return reportPacked;
    }

    /// <summary>
    /// What a run that is already packed on disk (an incremental-cache hit) reports for it: the packed path, and adds
    /// to <paramref name="warnings"/> exactly the lines <see cref="Pack"/> adds for it. Packs nothing.
    /// </summary>
    internal static string DescribePacked(string assemblyPath, PackingSettings packing, ICollection<string> warnings)
    {
        var packed = packing.IsPortable
            ? ManagedLauncherPacker.LauncherPathFor(assemblyPath)
            : NativePacker.OutputPathFor(assemblyPath, packing.Rid);
        AddPackedWarnings(assemblyPath, packing, packed, warnings);
        return packed;
    }

    private static int AddPackedWarnings(
        string assemblyPath, PackingSettings packing, string packed, ICollection<string> warnings)
    {
        if (packing.IsPortable)
        {
            warnings.Add("Packed launcher: " + packed);
            return 1;
        }

        var count = 1;
        warnings.Add("Packed native host: " + packed);
        if (packing.IsWindowsNative &&
            string.Equals(Path.GetExtension(assemblyPath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add(DllExtensionWarning);
            count++;
        }

        if (packing.IsPosixNative && OperatingSystem.IsWindows())
        {
            var fileName = Path.GetFileName(packed);
            var macHint = packing.IsNativeMacOsArm64
                ? $" and 'codesign --force --sign - \"{fileName}\"'"
                : "";
            warnings.Add(
                $"Cross-packed POSIX native host ({NativePacker.NormalizeRid(packing.Rid)}) from Windows: " +
                $"run 'chmod +x \"{fileName}\"'{macHint} on the target OS.");
            count++;
        }

        return count;
    }

    /// <summary>
    /// The files packing writes beside <paramref name="assemblyPath"/>: the runtime configuration of the native host, or the
    /// managed launcher and its runtime configuration. Nothing when packing is off. Computes names only; touches no file.
    /// </summary>
    public static IEnumerable<string> SidecarPaths(string assemblyPath, PackingSettings packing)
    {
        if (!packing.Enabled)
            yield break;

        if (packing.IsPortable)
        {
            yield return ManagedLauncherPacker.LauncherPathFor(assemblyPath);
            yield return ManagedLauncherPacker.RuntimeConfigPathFor(assemblyPath);
        }
        else
        {
            yield return NativePacker.RuntimeConfigPathFor(NativePacker.OutputPathFor(assemblyPath, packing.Rid));
        }
    }
}
