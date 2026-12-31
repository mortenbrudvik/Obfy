namespace Obfy.Core.Extensions;

/// <summary>
/// Declares one user-facing setting an extension contributes.
/// Future CLI/Studio/MSBuild wiring will map these onto flags, Protection cards, and properties;
/// the prototype only carries the metadata.
/// </summary>
/// <param name="Key">
/// Dotted configuration key under an extension-owned root (e.g. <c>extensions.sampleNoop.enabled</c>).
/// Must not collide with built-in <c>ObfySettings</c> property names.
/// </param>
/// <param name="DisplayName">Short label for Studio / CLI help.</param>
/// <param name="Description">One-line help text.</param>
/// <param name="ValueKind">Primitive kind for validation and UI controls.</param>
/// <param name="DefaultValue">Default when the key is absent from configuration.</param>
public sealed record ObfuscationExtensionSettingDescriptor(
    string Key,
    string DisplayName,
    string Description,
    ObfuscationExtensionSettingKind ValueKind,
    object? DefaultValue = null);

/// <summary>Supported value kinds for <see cref="ObfuscationExtensionSettingDescriptor"/>.</summary>
public enum ObfuscationExtensionSettingKind
{
    /// <summary>Boolean toggle.</summary>
    Boolean = 0,

    /// <summary>Integer (intensity, counts, …).</summary>
    Integer = 1,

    /// <summary>Free-form string.</summary>
    String = 2,

    /// <summary>Closed set of string tokens.</summary>
    Choice = 3
}
