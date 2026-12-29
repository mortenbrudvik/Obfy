namespace Obfy.Attributes;

/// <summary>
/// Protection features that can be targeted or excluded via Obfy declarative attributes.
/// </summary>
[Flags]
public enum ObfyFeature
{
    /// <summary>No feature.</summary>
    None = 0,

    /// <summary>Symbol renaming (types, methods, fields, properties, events, parameters, namespaces).</summary>
    Renaming = 1 << 0,

    /// <summary>Control-flow obfuscation.</summary>
    ControlFlow = 1 << 1,

    /// <summary>String literal encryption.</summary>
    Strings = 1 << 2,

    /// <summary>Numeric constant encryption and MBA expressions.</summary>
    Constants = 1 << 3,

    /// <summary>Tier-3 polymorphic IL virtualization.</summary>
    Virtualization = 1 << 4,

    /// <summary>Anti-decompiler IL confusion.</summary>
    AntiDecompiler = 1 << 5,

    /// <summary>Pre-JIT native x64/ARM64 leaf offloading.</summary>
    NativeOffload = 1 << 6,

    /// <summary>PE method-body IL encryption (eager, lazy, or JIT-hook).</summary>
    MethodEncryption = 1 << 7,

    /// <summary>Unused metadata pruning.</summary>
    Pruning = 1 << 8,

    /// <summary>All Obfy protection features.</summary>
    All = ~0
}

/// <summary>
/// Base class for Obfy declarative protection attributes. All Obfy attributes are stripped from the
/// protected assembly by default (<c>metadata.stripObfyAttributes: true</c>) unless
/// <see cref="StripAfterObfuscation"/> is set to <see langword="false"/>.
/// </summary>
public abstract class ObfyAttribute : Attribute
{
    /// <summary>
    /// When applied to a type, whether the directive also applies to its members and nested types.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool ApplyToMembers { get; set; } = true;

    /// <summary>
    /// Whether Obfy should remove this attribute from the protected assembly after obfuscation.
    /// Defaults to <see langword="true"/> so <c>Obfy.Attributes.dll</c> is not needed at runtime.
    /// </summary>
    public bool StripAfterObfuscation { get; set; } = true;
}

/// <summary>
/// Preserves the annotated type or member's name and prevents unused-metadata pruning while still
/// allowing body protections (string encryption, control flow, virtualization, etc.).
/// </summary>
[AttributeUsage(
    AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct |
    AttributeTargets.Enum | AttributeTargets.Interface | AttributeTargets.Delegate |
    AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property |
    AttributeTargets.Field | AttributeTargets.Event | AttributeTargets.Parameter,
    AllowMultiple = false,
    Inherited = false)]
public sealed class ObfyKeepAttribute : ObfyAttribute
{
    /// <summary>Optional human-readable reason for preserving this symbol.</summary>
    public string? Reason { get; set; }
}

/// <summary>
/// Excludes the annotated type or member from one or more Obfy protection features.
/// </summary>
[AttributeUsage(
    AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct |
    AttributeTargets.Enum | AttributeTargets.Interface | AttributeTargets.Delegate |
    AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property |
    AttributeTargets.Field | AttributeTargets.Event,
    AllowMultiple = true,
    Inherited = false)]
public sealed class ObfyExcludeAttribute : ObfyAttribute
{
    /// <summary>Creates an exclusion for <paramref name="features"/> (defaults to <see cref="ObfyFeature.All"/>).</summary>
    public ObfyExcludeAttribute(ObfyFeature features = ObfyFeature.All)
    {
        Features = features;
    }

    /// <summary>The protection feature(s) to exclude.</summary>
    public ObfyFeature Features { get; }
}

/// <summary>
/// Explicitly targets the annotated type or member for one or more Obfy protection features
/// (including when a pass runs in <c>AttributedOnly</c> target mode).
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Constructor,
    AllowMultiple = true,
    Inherited = false)]
public sealed class ObfyIncludeAttribute : ObfyAttribute
{
    /// <summary>Creates an inclusion directive for <paramref name="features"/>.</summary>
    public ObfyIncludeAttribute(ObfyFeature features = ObfyFeature.All)
    {
        Features = features;
    }

    /// <summary>The protection feature(s) to apply.</summary>
    public ObfyFeature Features { get; }
}

/// <summary>
/// Marks a type or method as a target for Obfy IL virtualization (<c>virtualization.targetMode: "AttributedOnly"</c> or standard mode).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ObfyVirtualizeAttribute : ObfyAttribute
{
}

/// <summary>
/// Marks a type or static leaf method as a target for Obfy Pre-JIT native offloading (<c>protection.nativeOffloadTargetMode: "AttributedOnly"</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ObfyNativeOffloadAttribute : ObfyAttribute
{
}

/// <summary>
/// Marks a type or method as a target for Obfy method-body IL encryption (<c>protection.methodEncryptionTargetMode: "AttributedOnly"</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ObfyEncryptMethodAttribute : ObfyAttribute
{
}

/// <summary>
/// Marks a type or method as a target for Obfy string literal encryption.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ObfyEncryptStringsAttribute : ObfyAttribute
{
}

/// <summary>
/// Marks a type or method for Obfy control-flow obfuscation, with an optional per-member intensity override (0–100).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ObfyControlFlowAttribute : ObfyAttribute
{
    /// <summary>
    /// Optional per-member control-flow intensity (0–100). Leave at <c>-1</c> to use the configured global intensity.
    /// </summary>
    public int Intensity { get; set; } = -1;
}

/// <summary>
/// Controls whether the annotated type or member is excluded from or included in symbol renaming.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum |
    AttributeTargets.Interface | AttributeTargets.Delegate |
    AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Event,
    AllowMultiple = false,
    Inherited = false)]
public sealed class ObfyRenameAttribute : ObfyAttribute
{
    /// <summary>When <see langword="true"/> (default), preserves the symbol's name; when <see langword="false"/>, allows renaming.</summary>
    public bool Exclude { get; set; } = true;
}
