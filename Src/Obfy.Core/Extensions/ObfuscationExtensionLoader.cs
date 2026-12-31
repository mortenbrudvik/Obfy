using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

namespace Obfy.Core.Extensions;

/// <summary>
/// Discovers and instantiates <see cref="IObfuscationExtension"/> implementations.
/// <para>
/// Default hosts do <em>not</em> call this. Probe directories are opt-in so existing installs
/// keep the built-in pipeline only. Future Pro unlock will filter candidates before
/// <see cref="LoadFromDirectory"/> (or after, before Autofac registration) using
/// <c>Obfy.Licensing</c> — that gate is intentionally not wired in this prototype.
/// </para>
/// </summary>
public static class ObfuscationExtensionLoader
{
    /// <summary>
    /// File name pattern used when probing a directory. Matches both MIT samples and future
    /// <c>Obfy.Pro.*.dll</c> packages without requiring a proprietary suffix.
    /// </summary>
    public const string DefaultSearchPattern = "*ObfyExtension*.dll";

    /// <summary>
    /// Loads extensions from assemblies already in memory (tests and hosts that control loading).
    /// Only assemblies marked with <see cref="ObfyExtensionAttribute"/> are scanned unless
    /// <paramref name="requireExtensionAttribute"/> is <see langword="false"/>.
    /// </summary>
    public static IReadOnlyList<ObfuscationExtensionLoadResult> LoadFromAssemblies(
        IEnumerable<Assembly> assemblies,
        IObfuscationExtensionContext? context = null,
        bool requireExtensionAttribute = true)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        var ctx = context ?? DefaultObfuscationExtensionContext.Instance;
        var results = new List<ObfuscationExtensionLoadResult>();

        foreach (var assembly in assemblies)
        {
            if (assembly is null)
                continue;

            results.AddRange(LoadFromAssembly(assembly, ctx, sourcePath: null, requireExtensionAttribute));
        }

        return results;
    }

    /// <summary>
    /// Probes <paramref name="directory"/> for <see cref="DefaultSearchPattern"/> (or
    /// <paramref name="searchPattern"/>) DLLs, loads each into a collectible
    /// <see cref="AssemblyLoadContext"/>, and instantiates public parameterless
    /// <see cref="IObfuscationExtension"/> types. Missing directories yield an empty list
    /// (not an error) so hosts can pass a default path that may not exist yet.
    /// </summary>
    public static IReadOnlyList<ObfuscationExtensionLoadResult> LoadFromDirectory(
        string directory,
        IObfuscationExtensionContext? context = null,
        string searchPattern = DefaultSearchPattern,
        bool requireExtensionAttribute = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
            return [];

        var ctx = context ?? DefaultObfuscationExtensionContext.Instance;
        var results = new List<ObfuscationExtensionLoadResult>();
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, searchPattern, SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return
            [
                ObfuscationExtensionLoadResult.Skipped(
                    $"Could not enumerate extension directory '{directory}': {ex.GetType().Name}.")
            ];
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            results.AddRange(LoadFromPath(path, ctx, requireExtensionAttribute));
        }

        return results;
    }

    /// <summary>Loads a single assembly file and instantiates its extensions.</summary>
    public static IReadOnlyList<ObfuscationExtensionLoadResult> LoadFromPath(
        string assemblyPath,
        IObfuscationExtensionContext? context = null,
        bool requireExtensionAttribute = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        var ctx = context ?? DefaultObfuscationExtensionContext.Instance;

        if (!File.Exists(assemblyPath))
        {
            return
            [
                ObfuscationExtensionLoadResult.Skipped(
                    $"Extension assembly was not found: '{Path.GetFileName(assemblyPath)}'.",
                    assemblyPath)
            ];
        }

        Assembly assembly;
        try
        {
            // Collectible ALC keeps the MIT host free to unload a rejected Pro candidate later.
            var alc = new AssemblyLoadContext($"obfy-ext-{Path.GetFileNameWithoutExtension(assemblyPath)}", isCollectible: true);
            assembly = alc.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        }
        catch (Exception ex)
        {
            return
            [
                ObfuscationExtensionLoadResult.Skipped(
                    $"Failed to load extension assembly '{Path.GetFileName(assemblyPath)}' ({ex.GetType().Name}).",
                    assemblyPath)
            ];
        }

        return LoadFromAssembly(assembly, ctx, assemblyPath, requireExtensionAttribute);
    }

    private static IReadOnlyList<ObfuscationExtensionLoadResult> LoadFromAssembly(
        Assembly assembly,
        IObfuscationExtensionContext context,
        string? sourcePath,
        bool requireExtensionAttribute)
    {
        if (requireExtensionAttribute
            && assembly.GetCustomAttribute<ObfyExtensionAttribute>() is null)
        {
            return
            [
                ObfuscationExtensionLoadResult.Skipped(
                    $"Assembly '{assembly.GetName().Name}' is not marked with [ObfyExtension] and was skipped.",
                    sourcePath)
            ];
        }

        Type[] types;
        try
        {
            types = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(static t => t is not null).Cast<Type>().ToArray();
        }
        catch (Exception ex)
        {
            return
            [
                ObfuscationExtensionLoadResult.Skipped(
                    $"Could not reflect extension types in '{assembly.GetName().Name}' ({ex.GetType().Name}).",
                    sourcePath)
            ];
        }

        var results = new List<ObfuscationExtensionLoadResult>();
        foreach (var type in types)
        {
            if (type.IsAbstract || type.IsInterface || !typeof(IObfuscationExtension).IsAssignableFrom(type))
                continue;

            var ctor = type.GetConstructor(Type.EmptyTypes);
            if (ctor is null || !ctor.IsPublic)
            {
                results.Add(ObfuscationExtensionLoadResult.Skipped(
                    $"Extension type '{type.FullName}' needs a public parameterless constructor.",
                    sourcePath));
                continue;
            }

            IObfuscationExtension extension;
            try
            {
                extension = (IObfuscationExtension)Activator.CreateInstance(type)!;
            }
            catch (Exception ex)
            {
                results.Add(ObfuscationExtensionLoadResult.Skipped(
                    $"Failed to create extension '{type.FullName}' ({ex.GetType().Name}).",
                    sourcePath));
                continue;
            }

            if (extension.MinCoreApiVersion > ObfuscationExtensionApi.Version)
            {
                results.Add(ObfuscationExtensionLoadResult.Skipped(
                    $"Extension '{extension.Id}' requires Obfy.Core extension API {extension.MinCoreApiVersion}, " +
                    $"but this host exposes {ObfuscationExtensionApi.Version}.",
                    sourcePath));
                continue;
            }

            // CreateObfuscators is invoked later by ObfuscationExtensionRegistration (once per host).
            context.LoggerFactory
                .CreateLogger(typeof(ObfuscationExtensionLoader))
                .LogDebug("Discovered extension {ExtensionId} from {Assembly}", extension.Id, assembly.GetName().Name);
            results.Add(ObfuscationExtensionLoadResult.Loaded(extension, sourcePath));
        }

        if (results.Count == 0)
        {
            results.Add(ObfuscationExtensionLoadResult.Skipped(
                $"No public IObfuscationExtension type found in '{assembly.GetName().Name}'.",
                sourcePath));
        }

        return results;
    }
}
