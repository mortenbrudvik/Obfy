using System;

namespace Obfy.Attributes
{
    /// <summary>
    /// Protection features that can be targeted or excluded via Obfy declarative attributes inside Unity projects.
    /// Mirrors <c>Obfy.Attributes.ObfyFeature</c> and is automatically stripped during obfuscation.
    /// </summary>
    [Flags]
    public enum ObfyFeature
    {
        None = 0,
        Renaming = 1 << 0,
        ControlFlow = 1 << 1,
        Strings = 1 << 2,
        Constants = 1 << 3,
        Virtualization = 1 << 4,
        AntiDecompiler = 1 << 5,
        NativeOffload = 1 << 6,
        MethodEncryption = 1 << 7,
        Pruning = 1 << 8,
        All = ~0
    }

    /// <summary>Base attribute for Obfy Unity declarative rules (stripped automatically during player builds).</summary>
    public abstract class ObfyAttribute : Attribute
    {
        public bool ApplyToMembers { get; set; } = true;
        public bool StripAfterObfuscation { get; set; } = true;
    }

    /// <summary>Preserves the annotated type or member name while still applying body protections.</summary>
    [AttributeUsage(
        AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct |
        AttributeTargets.Enum | AttributeTargets.Interface | AttributeTargets.Delegate |
        AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property |
        AttributeTargets.Field | AttributeTargets.Event | AttributeTargets.Parameter,
        AllowMultiple = false,
        Inherited = false)]
    public sealed class ObfyKeepAttribute : ObfyAttribute
    {
        public string Reason { get; set; }
    }

    /// <summary>Excludes the annotated type or member from one or more Obfy passes.</summary>
    [AttributeUsage(
        AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct |
        AttributeTargets.Enum | AttributeTargets.Interface | AttributeTargets.Delegate |
        AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property |
        AttributeTargets.Field | AttributeTargets.Event,
        AllowMultiple = true,
        Inherited = false)]
    public sealed class ObfyExcludeAttribute : ObfyAttribute
    {
        public ObfyExcludeAttribute(ObfyFeature features = ObfyFeature.All)
        {
            Features = features;
        }

        public ObfyFeature Features { get; }
    }

    /// <summary>Explicitly targets the annotated type or member for Obfy protections.</summary>
    [AttributeUsage(
        AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Constructor,
        AllowMultiple = true,
        Inherited = false)]
    public sealed class ObfyIncludeAttribute : ObfyAttribute
    {
        public ObfyIncludeAttribute(ObfyFeature features = ObfyFeature.All)
        {
            Features = features;
        }

        public ObfyFeature Features { get; }
    }

    /// <summary>Targets a method, constructor, or type for static-dispatch IL2CPP-safe virtualization.</summary>
    [AttributeUsage(
        AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Constructor,
        AllowMultiple = false,
        Inherited = false)]
    public sealed class ObfyVirtualizeAttribute : ObfyAttribute
    {
    }

    /// <summary>Forces string literal encryption on the annotated type or method.</summary>
    [AttributeUsage(
        AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Constructor,
        AllowMultiple = false,
        Inherited = false)]
    public sealed class ObfyEncryptStringsAttribute : ObfyAttribute
    {
    }

    /// <summary>Overrides control-flow obfuscation intensity on the annotated type or method.</summary>
    [AttributeUsage(
        AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Constructor,
        AllowMultiple = false,
        Inherited = false)]
    public sealed class ObfyControlFlowAttribute : ObfyAttribute
    {
        public int Intensity { get; set; } = -1;
    }

    /// <summary>Forces or preserves symbol renaming on the annotated member.</summary>
    [AttributeUsage(
        AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum | AttributeTargets.Interface |
        AttributeTargets.Delegate | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field |
        AttributeTargets.Event,
        AllowMultiple = false,
        Inherited = false)]
    public sealed class ObfyRenameAttribute : ObfyAttribute
    {
        public bool Exclude { get; set; }
    }
}
