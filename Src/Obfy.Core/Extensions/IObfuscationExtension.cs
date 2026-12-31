using Obfy.Core.Obfuscators;

namespace Obfy.Core.Extensions;

/// <summary>
/// External protection-pass package that can contribute <see cref="IObfuscator"/> instances
/// (and optional settings/UI descriptors) to the Obfy pipeline.
/// <para>
/// Built-in techniques remain registered by <c>ObfuscationModule</c>. Extensions are opt-in:
/// hosts discover them with <see cref="ObfuscationExtensionLoader"/> and register the returned
/// obfuscators with Autofac (see <see cref="ObfuscationExtensionRegistration"/>). The default
/// CLI/Studio/MSBuild path does not probe the disk for extensions.
/// </para>
/// </summary>
public interface IObfuscationExtension
{
    /// <summary>
    /// Stable extension identity (e.g. <c>obfy.sample.noop</c>). Used in logs and diagnostics.
    /// </summary>
    string Id { get; }

    /// <summary>
    /// Human-readable name shown in CLI/Studio when the extension is loaded.
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// Lowest Obfy.Core API version this extension claims to support.
    /// Compared against <see cref="ObfuscationExtensionApi.Version"/> at load time.
    /// </summary>
    Version MinCoreApiVersion { get; }

    /// <summary>
    /// Optional settings and UI surface descriptors for CLI flags, Studio Protection cards,
    /// and MSBuild properties. Empty when the extension has no user-facing options yet.
    /// </summary>
    IReadOnlyList<ObfuscationExtensionSettingDescriptor> Settings { get; }

    /// <summary>
    /// Creates the obfuscators this extension contributes. Called once when the host registers
    /// the extension; returned instances are then registered as <see cref="IObfuscator"/>.
    /// </summary>
    /// <param name="context">Host services available to the extension (logging today).</param>
    IEnumerable<IObfuscator> CreateObfuscators(IObfuscationExtensionContext context);
}
