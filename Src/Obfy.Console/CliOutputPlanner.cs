using System.Reflection.PortableExecutable;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Services.Solution;

namespace Obfy.Console;

/// <summary>
/// Input classification, primary-assembly selection for closed-set merges, and output-path planning
/// for the CLI data-loss guard and execution modes.
/// </summary>
internal static class CliOutputPlanner
{
    internal static bool IsSolutionOrProject(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path);
        return extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSolutionFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path);
        return extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAssemblyFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".wasm", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSourceFile(string path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the CLI should run a closed-set on loose files: at least two assembly
    /// paths exist on disk, and the argument list contains no solution or project files.
    /// Does not inspect <c>--merge</c>; the caller must take the merge path first.
    /// Source files and other non-assemblies are skipped later; they do not disable closed-set.
    /// Unlike a solution session, this does not analyze projects or apply csproj hints.
    /// </summary>
    internal static bool ShouldUseLooseClosedSet(IReadOnlyList<FileInfo> inputs)
    {
        if (inputs.Count < 2)
            return false;

        foreach (var input in inputs)
        {
            if (IsSolutionOrProject(input.FullName))
                return false;
        }

        return inputs.Count(static i => IsAssemblyFile(i.FullName) && File.Exists(i.FullName)) >= 2;
    }

    /// <summary>
    /// Reorders <paramref name="assemblyPaths"/> for merging so an entry-point assembly (if present)
    /// is placed first as the ILRepack primary assembly, preserving relative order of all remaining inputs.
    /// </summary>
    internal static IReadOnlyList<string> OrderForMerge(IReadOnlyList<string> assemblyPaths)
    {
        ArgumentNullException.ThrowIfNull(assemblyPaths);
        if (assemblyPaths.Count <= 1)
            return assemblyPaths;

        var primaryIndex = -1;
        for (var i = 0; i < assemblyPaths.Count; i++)
        {
            if (HasEntryPoint(assemblyPaths[i]))
            {
                primaryIndex = i;
                break;
            }
        }

        if (primaryIndex <= 0)
            return assemblyPaths;

        var ordered = new string[assemblyPaths.Count];
        ordered[0] = assemblyPaths[primaryIndex];
        var writeIndex = 1;
        for (var i = 0; i < assemblyPaths.Count; i++)
        {
            if (i != primaryIndex)
                ordered[writeIndex++] = assemblyPaths[i];
        }

        return ordered;
    }

    internal static bool HasEntryPoint(string assemblyPath)
    {
        try
        {
            if (File.Exists(assemblyPath))
            {
                using var stream = File.OpenRead(assemblyPath);
                using var reader = new PEReader(stream);
                var corHeader = reader.PEHeaders.CorHeader;
                return corHeader is not null
                    && (corHeader.EntryPointTokenOrRelativeVirtualAddress != 0 || reader.PEHeaders.IsExe);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or NotSupportedException or ArgumentException)
        {
            // Fall back to extension check when the PE cannot be inspected here.
        }

        return Path.GetExtension(assemblyPath).Equals(".exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Where a merge is written: the first input's name in the output folder, or <c>{name}.merged{ext}</c> beside the
    /// first input when there is no folder.
    /// </summary>
    internal static string MergeOutputPath(FileInfo[] inputs, DirectoryInfo? output)
    {
        var primaryInput = inputs[0];
        return output != null
            ? Path.Combine(output.FullName, primaryInput.Name)
            : Path.Combine(
                Path.GetDirectoryName(primaryInput.FullName) ?? ".",
                Path.GetFileNameWithoutExtension(primaryInput.Name) + ".merged" + Path.GetExtension(primaryInput.Name));
    }

    /// <summary>
    /// The folder a closed set writes to when there is no <c>-o</c>: <c>obfy-out</c> beside the solution or project file,
    /// or beside the first assembly of a loose set.
    /// </summary>
    internal static string DefaultClosedSetFolder(string firstPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(firstPath)) ?? Directory.GetCurrentDirectory(), "obfy-out");

    /// <summary>
    /// What a run of separate files writes, by the rules <see cref="CliExecutionRunner"/> and the engine use: two or
    /// more existing C# files are one compilation (in the output folder or <c>obfy-src</c> beside the first), every other
    /// file is written alone (under its own name in the output folder, or as <c>name.obfuscated.ext</c> beside it).
    /// </summary>
    internal static IReadOnlyList<string> PlanStandardOutputs(FileInfo[] inputs, DirectoryInfo? output, ObfySettings settings)
    {
        RunPathGuard.NotePlanned();
        var planned = new List<string>();
        var present = inputs.Where(static input => input.Exists).ToList();
        var sources = present.Where(static input => IsSourceFile(input.FullName)).ToList();
        var compiledTogether = sources.Count >= 2;
        if (compiledTogether)
        {
            var folder = output?.FullName
                ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sources[0].FullName)) ?? ".", "obfy-src");
            planned.AddRange(SourceProcessor.PlanMultiFileOutputPaths([.. sources.Select(static s => s.FullName)], folder));
        }

        foreach (var input in present)
        {
            if (compiledTogether && IsSourceFile(input.FullName))
                continue;

            var written = output != null
                ? Path.Combine(output.FullName, input.Name)
                : ObfuscationService.GenerateOutputPath(input.FullName);
            planned.AddRange(IsAssemblyFile(written)
                ? RunPathGuard.WithCompanions(written, settings, cacheFile: true)
                : [written]);
        }

        return planned;
    }

    /// <summary>What a merge writes: the merged file, its packing files and its cache file.</summary>
    internal static IReadOnlyList<string> PlanMergeOutputs(FileInfo[] inputs, DirectoryInfo? output, ObfySettings settings)
    {
        RunPathGuard.NotePlanned();
        return [.. RunPathGuard.WithCompanions(MergeOutputPath(inputs, output), settings, cacheFile: true)];
    }

    /// <summary>
    /// What a closed set writes under <paramref name="outputDirectory"/>: each assembly under the engine's own name for it
    /// (a shared name goes into a folder of its own), or the single merged file (named for an entry-point assembly when
    /// present) when the set is merged.
    /// </summary>
    internal static IReadOnlyList<string> PlanClosedSetOutputs(
        IReadOnlyList<string> assemblyPaths, string outputDirectory, bool merged, ObfySettings settings)
    {
        RunPathGuard.NotePlanned();
        if (assemblyPaths.Count == 0)
            return [];

        if (merged)
        {
            var primary = OrderForMerge(assemblyPaths)[0];
            return [.. RunPathGuard.WithCompanions(Path.Combine(outputDirectory, Path.GetFileName(primary)), settings, cacheFile: true)];
        }

        var relative = ClosedSetProcessor.PlanRelativeOutputPaths(assemblyPaths);
        return [.. relative.SelectMany(name => RunPathGuard.WithCompanions(Path.Combine(outputDirectory, name), settings, cacheFile: false))];
    }
}
