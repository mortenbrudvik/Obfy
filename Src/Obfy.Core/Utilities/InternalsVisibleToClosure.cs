using dnlib.DotNet;

namespace Obfy.Core.Utilities;

/// <summary>
/// Analyzes <see cref="System.Runtime.CompilerServices.InternalsVisibleToAttribute"/> relationships
/// across a single module or a multi-assembly closed set (<c>.sln</c>/<c>.slnx</c>).
/// Distinguishes in-set friend assemblies (whose cross-assembly <c>internal</c> references are rewritten
/// cohesively during closed-set renaming) from external friends outside the obfuscation set (whose
/// presence requires preserving friend-visible <c>internal</c> symbols unless explicitly opted out).
/// </summary>
public sealed class InternalsVisibleToClosure
{
    private const string InternalsVisibleToFullName =
        "System.Runtime.CompilerServices.InternalsVisibleToAttribute";

    private readonly Dictionary<ModuleDef, List<string>> _inSetFriends;
    private readonly Dictionary<ModuleDef, List<string>> _externalFriends;

    private InternalsVisibleToClosure(
        Dictionary<ModuleDef, List<string>> inSetFriends,
        Dictionary<ModuleDef, List<string>> externalFriends)
    {
        _inSetFriends = inSetFriends;
        _externalFriends = externalFriends;
    }

    /// <summary>
    /// Empty closure with no friend relationships.
    /// </summary>
    public static InternalsVisibleToClosure Empty { get; } = new(new(), new());

    /// <summary>
    /// Builds the <c>[InternalsVisibleTo]</c> closure for a single module or multi-module closed set.
    /// </summary>
    public static InternalsVisibleToClosure Analyze(IReadOnlyList<ModuleDef> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        if (modules.Count == 0)
            return Empty;

        var inSetAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (module.Assembly?.Name?.String is { Length: > 0 } name)
                inSetAssemblyNames.Add(name);
        }

        var inSet = new Dictionary<ModuleDef, List<string>>();
        var external = new Dictionary<ModuleDef, List<string>>();

        foreach (var module in modules)
        {
            var friends = ExtractFriendAssemblyNames(module.Assembly);
            if (friends.Count == 0)
                continue;

            var selfName = module.Assembly?.Name?.String;
            var modInSet = new List<string>();
            var modExternal = new List<string>();

            foreach (var friend in friends)
            {
                if (selfName is not null && string.Equals(friend, selfName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (inSetAssemblyNames.Contains(friend))
                    modInSet.Add(friend);
                else
                    modExternal.Add(friend);
            }

            if (modInSet.Count > 0)
                inSet[module] = modInSet;
            if (modExternal.Count > 0)
                external[module] = modExternal;
        }

        return new InternalsVisibleToClosure(inSet, external);
    }

    /// <summary>
    /// Extracts distinct friend assembly simple names declared via <c>[assembly: InternalsVisibleTo(...)]</c>.
    /// </summary>
    public static IReadOnlyList<string> ExtractFriendAssemblyNames(AssemblyDef? assembly)
    {
        if (assembly is null || !assembly.HasCustomAttributes)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var attr in assembly.CustomAttributes)
        {
            if (!string.Equals(attr.TypeFullName, InternalsVisibleToFullName, StringComparison.Ordinal))
                continue;
            if (attr.ConstructorArguments.Count == 0)
                continue;

            var raw = attr.ConstructorArguments[0].Value switch
            {
                UTF8String utf => utf.String,
                string text => text,
                _ => null
            };
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var comma = raw.IndexOf(',');
            var simpleName = (comma < 0 ? raw : raw[..comma]).Trim();
            if (simpleName.Length > 0 && seen.Add(simpleName))
                result.Add(simpleName);
        }

        return result;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="module"/> grants friend access to at least
    /// one assembly outside the current obfuscation set.
    /// </summary>
    public bool HasExternalFriends(ModuleDef module) =>
        _externalFriends.TryGetValue(module, out var list) && list.Count > 0;

    /// <summary>
    /// Returns the friend assembly names granted access by <paramref name="module"/> that are outside
    /// the current obfuscation set.
    /// </summary>
    public IReadOnlyList<string> GetExternalFriends(ModuleDef module) =>
        _externalFriends.TryGetValue(module, out var list) ? list : [];

    /// <summary>
    /// Returns the friend assembly names granted access by <paramref name="module"/> that are inside
    /// the current obfuscation set.
    /// </summary>
    public IReadOnlyList<string> GetInSetFriends(ModuleDef module) =>
        _inSetFriends.TryGetValue(module, out var list) ? list : [];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="type"/> is accessible to a friend assembly
    /// granted <c>[InternalsVisibleTo]</c> (top-level <c>public</c> or <c>internal</c>, or nested
    /// non-private inside a friend-visible enclosing type).
    /// </summary>
    public static bool IsFriendVisible(TypeDef? type)
    {
        if (type is null || type.IsGlobalModuleType)
            return false;

        var current = type;
        while (current is not null)
        {
            if (current.IsNested)
            {
                if (current.IsNestedPrivate)
                    return false;
            }
            // Top-level types in C# are either Public or NotPublic (internal) — both are visible to friends.
            current = current.DeclaringType;
        }

        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="method"/> is accessible to a friend assembly
    /// (non-private method on a friend-visible type).
    /// </summary>
    public static bool IsFriendVisible(MethodDef? method)
    {
        if (method is null || method.IsPrivate)
            return false;

        return IsFriendVisible(method.DeclaringType);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="field"/> is accessible to a friend assembly
    /// (non-private field on a friend-visible type).
    /// </summary>
    public static bool IsFriendVisible(FieldDef? field)
    {
        if (field is null || field.IsPrivate)
            return false;

        return IsFriendVisible(field.DeclaringType);
    }
}
