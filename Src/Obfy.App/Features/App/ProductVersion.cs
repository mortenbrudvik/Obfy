using System.Reflection;

namespace Obfy.App.Features.App;

/// <summary>
/// The product version of the running Obfy engine, without the build metadata after <c>+</c>. Read once from the
/// Obfy.Core assembly and cached, so <c>app.info</c> and <c>app.about</c> always report the same string.
/// </summary>
public static class ProductVersion
{
    // Obfy.Core carries the product version; this assembly is only a layer on top of it.
    private static readonly Lazy<string> Value = new(Read);

    /// <summary>The informational version without build metadata, falling back to the assembly version, else "unknown".</summary>
    public static string Current => Value.Value;

    private static string Read()
    {
        var assembly = typeof(Obfy.Core.Models.ObfySettings).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }

        var version = assembly.GetName().Version;
        return version is null ? "unknown" : $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
