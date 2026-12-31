namespace Obfy.Core.Extensions;

/// <summary>
/// Marks an assembly as an Obfy protection-pass extension package.
/// <see cref="ObfuscationExtensionLoader"/> only scans assemblies that carry this attribute
/// (or that were passed explicitly), so ordinary dependency DLLs in a probe folder are ignored.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class ObfyExtensionAttribute : Attribute
{
    /// <summary>
    /// Optional hint matching <see cref="IObfuscationExtension.Id"/>. Informational only;
    /// discovery still reflects over public parameterless <see cref="IObfuscationExtension"/> types.
    /// </summary>
    public string? Id { get; init; }
}
