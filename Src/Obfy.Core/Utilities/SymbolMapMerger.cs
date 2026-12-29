namespace Obfy.Core.Utilities;

/// <summary>
/// Merges per-module symbol maps from a solution, closed set, or multi-assembly run into a single
/// deterministically ordered map, disambiguating colliding keys across assemblies using
/// <c>[ModuleLabel] </c> prefixes compatible with <see cref="Services.StackTraceDecoder"/>.
/// </summary>
public static class SymbolMapMerger
{
    /// <summary>
    /// Merges <paramref name="moduleMaps"/> into a single ordinally sorted dictionary.
    /// Keys that map to distinct obfuscated names across modules are disambiguated as
    /// <c>Kind:[ModuleLabel] OriginalName</c>.
    /// </summary>
    public static Dictionary<string, string> Merge(
        IEnumerable<(string ModuleLabel, IReadOnlyDictionary<string, string> Map)> moduleMaps)
    {
        ArgumentNullException.ThrowIfNull(moduleMaps);
        var entries = moduleMaps.ToList();

        var targetsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var collidingKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (_, map) in entries)
        {
            foreach (var (key, target) in map)
            {
                if (collidingKeys.Contains(key))
                    continue;

                if (targetsByKey.TryGetValue(key, out var existing))
                {
                    if (!string.Equals(existing, target, StringComparison.Ordinal))
                        collidingKeys.Add(key);
                }
                else
                {
                    targetsByKey[key] = target;
                }
            }
        }

        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (moduleLabel, map) in entries)
        {
            foreach (var (key, target) in map)
            {
                if (!collidingKeys.Contains(key))
                {
                    sorted[key] = target;
                    continue;
                }

                sorted[DisambiguateKey(key, moduleLabel)] = target;
            }
        }

        return new Dictionary<string, string>(sorted, StringComparer.Ordinal);
    }

    /// <summary>
    /// Prefixes the symbol name portion of a <c>Kind:Name</c> key with <c>[moduleLabel] </c>.
    /// </summary>
    public static string DisambiguateKey(string key, string moduleLabel)
    {
        var colon = key.IndexOf(':');
        if (colon > 0 && colon < key.Length - 1)
            return $"{key[..(colon + 1)]}[{moduleLabel}] {key[(colon + 1)..]}";

        return $"{key} [{moduleLabel}]";
    }

    /// <summary>
    /// Strips an optional leading <c>[ModuleLabel] </c> disambiguation prefix from a key body
    /// (the substring after <c>Type:</c>, <c>Method:</c>, or <c>Namespace:</c>).
    /// </summary>
    public static string StripModulePrefix(string keyBody, out string? moduleLabel)
    {
        moduleLabel = null;
        if (keyBody.Length > 3 && keyBody[0] == '[')
        {
            var close = keyBody.IndexOf("] ", StringComparison.Ordinal);
            if (close > 1 && close + 2 < keyBody.Length)
            {
                moduleLabel = keyBody[1..close];
                return keyBody[(close + 2)..];
            }
        }

        return keyBody;
    }
}
