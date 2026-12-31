using Autofac;
using Obfy.Core.Obfuscators;

namespace Obfy.Core.Extensions;

/// <summary>
/// Autofac helpers that register obfuscators contributed by loaded extensions.
/// Built-in <c>ObfuscationModule</c> registrations are unchanged; call these only when a host
/// has successfully loaded (and, in a future Pro build, licensed) extensions.
/// </summary>
public static class ObfuscationExtensionRegistration
{
    /// <summary>
    /// Registers every obfuscator returned by <see cref="IObfuscationExtension.CreateObfuscators"/>
    /// as <see cref="IObfuscator"/> for the current container. Duplicate extension ids are skipped
    /// after the first success so a probe folder cannot register the same package twice.
    /// </summary>
    public static IReadOnlyList<IObfuscationExtension> RegisterExtensions(
        ContainerBuilder builder,
        IEnumerable<IObfuscationExtension> extensions,
        IObfuscationExtensionContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(extensions);

        var ctx = context ?? DefaultObfuscationExtensionContext.Instance;
        var registered = new List<IObfuscationExtension>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var extension in extensions)
        {
            if (extension is null)
                continue;

            if (string.IsNullOrWhiteSpace(extension.Id) || !seenIds.Add(extension.Id))
                continue;

            IEnumerable<IObfuscator> obfuscators;
            try
            {
                obfuscators = extension.CreateObfuscators(ctx) ?? [];
            }
            catch
            {
                continue;
            }

            foreach (var obfuscator in obfuscators)
            {
                if (obfuscator is null)
                    continue;

                builder.RegisterInstance(obfuscator)
                    .As<IObfuscator>()
                    .ExternallyOwned();
            }

            registered.Add(extension);
        }

        return registered;
    }

    /// <summary>
    /// Convenience overload: registers only successfully loaded extensions from
    /// <paramref name="loadResults"/>.
    /// </summary>
    public static IReadOnlyList<IObfuscationExtension> RegisterLoadedExtensions(
        ContainerBuilder builder,
        IEnumerable<ObfuscationExtensionLoadResult> loadResults,
        IObfuscationExtensionContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(loadResults);
        var extensions = loadResults
            .Where(static r => r.Success && r.Extension is not null)
            .Select(static r => r.Extension!);
        return RegisterExtensions(builder, extensions, context);
    }
}
