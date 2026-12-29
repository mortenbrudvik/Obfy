using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Obfy.Core.Models;

/// <summary>
/// Controls which eligible methods a targeted pass (<c>Virtualization</c>, <c>NativeOffload</c>,
/// <c>MethodEncryption</c>) processes.
/// </summary>
public enum ProtectionTargetMode
{
    /// <summary>Process all eligible methods allowed by exclusions and inclusions (default).</summary>
    [Description("All eligible")]
    All,

    /// <summary>
    /// Process only types/methods explicitly opted in via <c>Obfy.Attributes</c> (e.g.
    /// <c>[ObfyVirtualize]</c>, <c>[ObfyNativeOffload]</c>, <c>[ObfyEncryptMethod]</c>,
    /// <c>[ObfyInclude]</c>) or matching a feature-scoped rule in <c>inclusions.rules</c>.
    /// </summary>
    [Description("Attributed only")]
    AttributedOnly
}

/// <summary>
/// Metadata-aware selector rule evaluated against types and members in <c>exclusions.rules</c>
/// or <c>inclusions.rules</c>. All non-empty predicates on a rule are ANDed together; multiple rules
/// in a list are ORed together.
/// </summary>
public sealed class MemberSelectorRule
{
    /// <summary>Matches types/members decorated with a custom attribute matching this simple or full name (wildcards allowed).</summary>
    public string? HasAttribute { get; set; }

    /// <summary>Matches types (and their members) whose base-type chain contains a type matching this simple or full name (wildcards allowed).</summary>
    public string? InheritsFrom { get; set; }

    /// <summary>Matches types (and their members) implementing an interface matching this simple or full name (wildcards allowed).</summary>
    public string? Implements { get; set; }

    /// <summary>
    /// Matches member/type visibility: <c>Public</c>, <c>Internal</c>, <c>Protected</c>, <c>Private</c>, or <c>NonPublic</c> (case-insensitive).
    /// </summary>
    public string? Visibility { get; set; }

    /// <summary>Wildcard pattern on the declaring namespace.</summary>
    public string? Namespace { get; set; }

    /// <summary>Wildcard pattern on the type short name or full name.</summary>
    public string? Type { get; set; }

    /// <summary>Wildcard pattern on the member (method, field, property, or event) name.</summary>
    public string? Member { get; set; }

    /// <summary>Wildcard pattern on a method's return type or a field/property's type (simple or full name).</summary>
    public string? ReturnType { get; set; }

    /// <summary>
    /// Features this rule applies to (e.g. <c>["renaming", "pruning"]</c>). Empty means all features.
    /// </summary>
    public List<string> Features { get; set; } = new();

    [JsonIgnore]
    public bool HasAnyPredicate =>
        !string.IsNullOrWhiteSpace(HasAttribute) ||
        !string.IsNullOrWhiteSpace(InheritsFrom) ||
        !string.IsNullOrWhiteSpace(Implements) ||
        !string.IsNullOrWhiteSpace(Visibility) ||
        !string.IsNullOrWhiteSpace(Namespace) ||
        !string.IsNullOrWhiteSpace(Type) ||
        !string.IsNullOrWhiteSpace(Member) ||
        !string.IsNullOrWhiteSpace(ReturnType);

    [JsonIgnore]
    public bool HasMemberOnlyPredicate =>
        !string.IsNullOrWhiteSpace(Member) ||
        !string.IsNullOrWhiteSpace(ReturnType);

    public MemberSelectorRule Clone() => new()
    {
        HasAttribute = HasAttribute,
        InheritsFrom = InheritsFrom,
        Implements = Implements,
        Visibility = Visibility,
        Namespace = Namespace,
        Type = Type,
        Member = Member,
        ReturnType = ReturnType,
        Features = ObfySettings.CloneList(Features)
    };
}
