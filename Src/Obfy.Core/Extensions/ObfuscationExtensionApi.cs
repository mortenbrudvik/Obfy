using Obfy.Core.Obfuscators;

namespace Obfy.Core.Extensions;

/// <summary>
/// Version of the public extension contract shipped by Obfy.Core.
/// Bump the major component only for breaking changes to
/// <see cref="IObfuscationExtension"/> / <see cref="IObfuscator"/> that external modules rely on.
/// </summary>
public static class ObfuscationExtensionApi
{
    /// <summary>
    /// Current extension-contract version. Independent of the product <c>version.json</c>
    /// so the MIT surface can evolve without forcing every Pro module rebuild on a patch release.
    /// </summary>
    public static Version Version { get; } = new(1, 0, 0);
}
