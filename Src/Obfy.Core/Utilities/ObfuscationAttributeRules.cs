using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Honors <c>System.Reflection.ObfuscationAttribute</c>, <c>Obfy.Attributes.*</c> declarative
/// attributes, and metadata-aware <c>exclusions.rules</c> / <c>inclusions.rules</c> selectors on
/// types and members across both assembly (dnlib) and source (Roslyn) pipelines.
/// </summary>
public static class ObfuscationAttributeRules
{
    // Bit positions mirror Obfy.Attributes.ObfyFeature (kept decoupled so Obfy.Core has zero runtime dep on Obfy.Attributes).
    private const int FlagRenaming = 1 << 0;
    private const int FlagControlFlow = 1 << 1;
    private const int FlagStrings = 1 << 2;
    private const int FlagConstants = 1 << 3;
    private const int FlagVirtualization = 1 << 4;
    private const int FlagAntiDecompiler = 1 << 5;
    private const int FlagNativeOffload = 1 << 6;
    private const int FlagMethodEncryption = 1 << 7;
    private const int FlagPruning = 1 << 8;

    public static bool IsExcluded(IHasCustomAttribute provider, ObfuscationFeature feature, ICollection<string>? warnings = null)
    {
        if (provider is IMemberDef member)
            return IsExcluded(member, feature, warnings);

        return TryGetDirective(provider, feature, out var exclude, warnings) && exclude;
    }

    /// <summary>
    /// Member-level directive wins. Otherwise walks enclosing declaring types; the nearest
    /// declaring type with a directive applies only when that type's <c>ApplyToMembers</c> is true
    /// (framework default).
    /// </summary>
    public static bool IsExcluded(IMemberDef member, ObfuscationFeature feature, ICollection<string>? warnings = null)
    {
        if (TryGetDirective(member, feature, out var exclude, warnings))
            return exclude;

        for (var declaring = member.DeclaringType; declaring != null; declaring = declaring.DeclaringType)
        {
            if (TryGetDirective(declaring, feature, out var parentExclude, warnings))
                return parentExclude && ApplyToMembers(declaring, feature);
        }

        return false;
    }

    public static bool ApplyToMembers(TypeDef type, ObfuscationFeature feature)
    {
        bool? exact = null;
        bool? all = null;
        foreach (var attr in type.CustomAttributes)
        {
            if (IsObfuscationAttribute(attr))
            {
                var featureName = ReadFeature(attr);
                var apply = ReadNamedBool(attr, "ApplyToMembers", defaultValue: true);
                if (IsAllFeature(featureName))
                    all = apply;
                else if (MatchesFeature(featureName, feature))
                    exact = apply;
            }
            else if (TryClassifyObfyAttribute(attr, feature, out _, out var isExact))
            {
                var apply = ReadNamedBool(attr, "ApplyToMembers", defaultValue: true);
                if (isExact)
                    exact = apply;
                else
                    all = apply;
            }
        }

        if (exact.HasValue)
            return exact.Value;
        if (all.HasValue)
            return all.Value;
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="member"/> (or an enclosing type with
    /// <c>ApplyToMembers = true</c>) carries an explicit Obfy include/shorthand attribute for
    /// <paramref name="feature"/> (e.g. <c>[ObfyVirtualize]</c>, <c>[ObfyNativeOffload]</c>,
    /// <c>[ObfyEncryptMethod]</c>, <c>[ObfyInclude]</c>) or matches a rule in <c>inclusions.rules</c>
    /// scoped to <paramref name="feature"/>.
    /// </summary>
    public static bool HasExplicitInclude(IMemberDef member, ObfuscationFeature feature, ObfySettings? settings = null)
    {
        if (HasExplicitIncludeAttribute(member, feature))
            return true;

        for (var declaring = member.DeclaringType; declaring is not null; declaring = declaring.DeclaringType)
        {
            if (HasExplicitIncludeAttribute(declaring, feature) && ApplyToMembers(declaring, feature))
                return true;
        }

        if (settings?.Inclusions?.Rules is { Count: > 0 } rules &&
            MemberRuleEvaluator.MatchesAnyRule(member, rules, feature))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads an optional per-member <c>[ObfyControlFlow(Intensity = N)]</c> override (0–100) from the
    /// method or its nearest enclosing type with <c>ApplyToMembers = true</c>.
    /// </summary>
    public static bool TryGetControlFlowIntensity(MethodDef method, out int intensity)
    {
        if (TryReadControlFlowIntensity(method, out intensity))
            return true;

        for (var declaring = method.DeclaringType; declaring is not null; declaring = declaring.DeclaringType)
        {
            if (TryReadControlFlowIntensity(declaring, out intensity) &&
                ApplyToMembers(declaring, ObfuscationFeature.ControlFlow))
            {
                return true;
            }
        }

        intensity = 0;
        return false;
    }

    public static bool MatchesInclusions(
        TypeDef? type,
        MethodDef? method,
        InclusionRules inclusions,
        ObfuscationFeature feature = ObfuscationFeature.All)
    {
        if (!inclusions.HasAny)
            return true;

        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (inclusions.Namespaces.Any(n => ObfuscatorHelpers.MatchesPattern(current.Namespace, n)))
                return true;
            if (inclusions.Types.Any(t => ObfuscatorHelpers.MatchesTypePattern(current, t)))
                return true;
        }

        if (method != null && inclusions.Methods.Any(m => ObfuscatorHelpers.MatchesPattern(method.Name, m)))
            return true;

        if (inclusions.Rules is { Count: > 0 } rules)
        {
            if (method is not null && MemberRuleEvaluator.MatchesAnyRule(method, rules, feature))
                return true;
            if (type is not null && MemberRuleEvaluator.MatchesAnyRule(type, rules, feature))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Type-level allow-list: a type is a candidate if a namespace/type pattern or selector rule matches,
    /// or (when only method/member patterns or rules are set) if any of its members match.
    /// </summary>
    public static bool TypeMayContainInclusions(
        TypeDef type,
        InclusionRules inclusions,
        ObfuscationFeature feature = ObfuscationFeature.All)
    {
        if (!inclusions.HasAny)
            return true;
        if (MatchesInclusions(type, null, inclusions, feature))
            return true;
        if (inclusions.Methods.Count > 0 &&
            type.Methods.Any(m => inclusions.Methods.Any(p => ObfuscatorHelpers.MatchesPattern(m.Name, p))))
        {
            return true;
        }
        if (inclusions.Rules is { Count: > 0 } rules &&
            MemberRuleEvaluator.MatchesAnyRule(type, rules, feature, allowMemberOnlyPredicates: true))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the type should be visited for member processing. A type-level exclude with
    /// <c>ApplyToMembers=true</c> skips the whole type; <c>ApplyToMembers=false</c> still
    /// visits members. Walks enclosing declaring types for nested types.
    /// </summary>
    public static bool AllowType(TypeDef type, ObfySettings settings, ObfuscationFeature feature, ICollection<string>? warnings = null)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (ObfuscatorHelpers.IsRuntimeHelper(current))
                return false;
            if (ObfuscatorHelpers.IsExcluded(current, settings.Exclusions))
                return false;
            if (MemberRuleEvaluator.MatchesAnyRule(current, settings.Exclusions.Rules, feature))
                return false;
        }

        if (IsExcluded(type, feature, warnings) && ApplyToMembers(type, feature))
            return false;
        return TypeMayContainInclusions(type, settings.Inclusions, feature);
    }

    public static bool AllowMethod(MethodDef method, ObfuscationFeature feature, ObfySettings settings, ICollection<string>? warnings = null) =>
        AllowMethod(method, settings, feature, warnings);

    public static bool AllowMethod(MethodDef method, ObfySettings settings, ObfuscationFeature feature, ICollection<string>? warnings = null)
    {
        if (IsExcluded(method, feature, warnings))
            return false;
        if (MemberRuleEvaluator.MatchesAnyRule(method, settings.Exclusions.Rules, feature))
            return false;
        if (!MatchesInclusions(method.DeclaringType, method, settings.Inclusions, feature))
            return false;
        return !ObfuscatorHelpers.MethodMatchesExclusion(method, settings.Exclusions);
    }

    public static bool IsExcludedByRules(IMemberDef member, ObfySettings settings, ObfuscationFeature feature) =>
        MemberRuleEvaluator.MatchesAnyRule(member, settings.Exclusions.Rules, feature);

    public static bool IsExcludedByRules(ISymbol symbol, ObfySettings settings, ObfuscationFeature feature) =>
        MemberRuleEvaluator.MatchesAnyRule(symbol, settings.Exclusions.Rules, feature);

    public static void WarnIfInclusionsMatchedNothing(ModuleDef module, ObfySettings settings, ICollection<string> warnings)
    {
        if (!settings.Inclusions.HasAny)
            return;
        if (module.GetTypes().Any(t => TypeMayContainInclusions(t, settings.Inclusions)))
            return;
        warnings.Add(
            "Inclusions matched 0 types/methods; nothing was obfuscated. Check namespaces/types/methods patterns.");
    }

    public static bool IsExcluded(ISymbol symbol, ObfuscationFeature feature, ICollection<string>? warnings = null)
    {
        if (TryGetSymbolDirective(symbol, feature, out var exclude, warnings))
            return exclude;

        var parent = symbol is INamedTypeSymbol named ? named.ContainingType : symbol.ContainingType;
        if (parent == null)
            return false;
        if (!IsExcluded(parent, feature, warnings))
            return false;
        return ReadSymbolApplyToMembers(parent, feature);
    }

    private static bool TryGetDirective(IHasCustomAttribute provider, ObfuscationFeature feature, out bool exclude, ICollection<string>? warnings)
    {
        exclude = false;
        if (!provider.HasCustomAttributes)
            return false;

        bool? exact = null;
        bool? all = null;
        var target = Describe(provider);
        var found = false;
        foreach (var attr in provider.CustomAttributes)
        {
            if (IsObfuscationAttribute(attr))
            {
                found = true;
                var featureName = ReadFeature(attr);
                NoteUnknownFeature(featureName, target, warnings);
                var value = ReadNamedBool(attr, "Exclude", defaultValue: true);
                if (IsAllFeature(featureName))
                    all = value;
                else if (MatchesFeature(featureName, feature))
                    exact = value;
            }
            else if (TryClassifyObfyAttribute(attr, feature, out var obfyExclude, out var isExact))
            {
                found = true;
                if (isExact)
                    exact = obfyExclude;
                else
                    all = obfyExclude;
            }
        }

        if (!found)
            return false;
        if (exact.HasValue)
        {
            exclude = exact.Value;
            return true;
        }
        if (all.HasValue)
        {
            exclude = all.Value;
            return true;
        }
        return false;
    }

    private static bool TryClassifyObfyAttribute(
        CustomAttribute attr,
        ObfuscationFeature requested,
        out bool exclude,
        out bool isExact)
    {
        exclude = false;
        isExact = true;

        var fullName = attr.TypeFullName;
        if (!ObfyAttributeStripper.IsObfyAttribute(fullName))
            return false;

        var simple = fullName["Obfy.Attributes.".Length..];
        switch (simple)
        {
            case "ObfyKeepAttribute":
                if (requested is ObfuscationFeature.Renaming or ObfuscationFeature.Pruning)
                {
                    exclude = true;
                    isExact = true;
                    return true;
                }
                return false;

            case "ObfyRenameAttribute":
                if (requested == ObfuscationFeature.Renaming)
                {
                    exclude = ReadNamedBool(attr, "Exclude", defaultValue: true);
                    isExact = true;
                    return true;
                }
                return false;

            case "ObfyExcludeAttribute":
                return TryMatchObfyFeatureMask(ReadConstructorFeatureMask(attr, defaultMask: ~0), requested, excludeFlag: true, out exclude, out isExact);

            case "ObfyIncludeAttribute":
                return TryMatchObfyFeatureMask(ReadConstructorFeatureMask(attr, defaultMask: ~0), requested, excludeFlag: false, out exclude, out isExact);

            case "ObfyVirtualizeAttribute":
                if (requested == ObfuscationFeature.Virtualization)
                {
                    exclude = false;
                    return true;
                }
                return false;

            case "ObfyNativeOffloadAttribute":
                if (requested == ObfuscationFeature.NativeOffload)
                {
                    exclude = false;
                    return true;
                }
                return false;

            case "ObfyEncryptMethodAttribute":
                if (requested == ObfuscationFeature.MethodEncryption)
                {
                    exclude = false;
                    return true;
                }
                return false;

            case "ObfyEncryptStringsAttribute":
                if (requested == ObfuscationFeature.Strings)
                {
                    exclude = false;
                    return true;
                }
                return false;

            case "ObfyControlFlowAttribute":
                if (requested == ObfuscationFeature.ControlFlow)
                {
                    exclude = false;
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static bool HasExplicitIncludeAttribute(IHasCustomAttribute provider, ObfuscationFeature requested)
    {
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            var fullName = attr.TypeFullName;
            if (!ObfyAttributeStripper.IsObfyAttribute(fullName))
                continue;

            var simple = fullName["Obfy.Attributes.".Length..];
            switch (simple)
            {
                case "ObfyIncludeAttribute":
                    var mask = ReadConstructorFeatureMask(attr, defaultMask: ~0);
                    if (FeatureMaskMatches(mask, requested))
                        return true;
                    break;
                case "ObfyVirtualizeAttribute" when requested == ObfuscationFeature.Virtualization:
                case "ObfyNativeOffloadAttribute" when requested == ObfuscationFeature.NativeOffload:
                case "ObfyEncryptMethodAttribute" when requested == ObfuscationFeature.MethodEncryption:
                case "ObfyEncryptStringsAttribute" when requested == ObfuscationFeature.Strings:
                case "ObfyControlFlowAttribute" when requested == ObfuscationFeature.ControlFlow:
                    return true;
            }
        }

        return false;
    }

    private static bool TryReadControlFlowIntensity(IHasCustomAttribute provider, out int intensity)
    {
        intensity = 0;
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            if (!string.Equals(attr.TypeFullName, "Obfy.Attributes.ObfyControlFlowAttribute", StringComparison.Ordinal))
                continue;

            foreach (var named in attr.NamedArguments)
            {
                if (named.Name == "Intensity" && named.Argument.Value is int v && v is >= 0 and <= 100)
                {
                    intensity = v;
                    return true;
                }
            }
        }

        return false;
    }

    private static int ReadConstructorFeatureMask(CustomAttribute attr, int defaultMask)
    {
        if (attr.HasConstructorArguments && attr.ConstructorArguments[0].Value is int mask)
            return mask;
        return defaultMask;
    }

    private static bool TryMatchObfyFeatureMask(
        int mask,
        ObfuscationFeature requested,
        bool excludeFlag,
        out bool exclude,
        out bool isExact)
    {
        exclude = excludeFlag;
        if (mask == ~0)
        {
            isExact = false;
            return true;
        }

        if (FeatureMaskMatches(mask, requested))
        {
            isExact = true;
            return true;
        }

        isExact = false;
        return false;
    }

    private static bool FeatureMaskMatches(int mask, ObfuscationFeature requested) => requested switch
    {
        ObfuscationFeature.Renaming => (mask & FlagRenaming) != 0,
        ObfuscationFeature.ControlFlow => (mask & FlagControlFlow) != 0,
        ObfuscationFeature.Strings => (mask & FlagStrings) != 0,
        ObfuscationFeature.Constants => (mask & FlagConstants) != 0,
        ObfuscationFeature.Virtualization => (mask & FlagVirtualization) != 0,
        ObfuscationFeature.AntiDecompiler => (mask & FlagAntiDecompiler) != 0,
        ObfuscationFeature.NativeOffload => (mask & FlagNativeOffload) != 0,
        ObfuscationFeature.MethodEncryption => (mask & FlagMethodEncryption) != 0,
        ObfuscationFeature.Pruning => (mask & FlagPruning) != 0,
        ObfuscationFeature.All => mask == ~0,
        _ => false
    };

    private static bool IsObfuscationAttribute(CustomAttribute attr)
    {
        var fullName = attr.TypeFullName;
        return fullName.Equals("System.Reflection.ObfuscationAttribute", StringComparison.Ordinal)
            || fullName.Equals("ObfuscationAttribute", StringComparison.Ordinal);
    }

    private static string ReadFeature(CustomAttribute attr)
    {
        foreach (var named in attr.NamedArguments)
        {
            if (named.Name != "Feature")
                continue;
            var text = ReadString(named.Argument.Value);
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        return "all";
    }

    private static string? ReadString(object? value) => value switch
    {
        string s => s,
        UTF8String u => UTF8String.ToSystemStringOrEmpty(u),
        _ => value?.ToString()
    };

    private static bool ReadNamedBool(CustomAttribute attr, string name, bool defaultValue)
    {
        foreach (var named in attr.NamedArguments)
        {
            if (named.Name == name && named.Argument.Value is bool b)
                return b;
        }

        return defaultValue;
    }

    private static bool IsAllFeature(string feature) =>
        string.IsNullOrWhiteSpace(feature) ||
        Normalize(feature).Equals("all", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesFeature(string feature, ObfuscationFeature requested)
    {
        var normalized = Normalize(feature);
        return requested switch
        {
            ObfuscationFeature.Renaming => normalized is "renaming" or "rename" or "symbols",
            ObfuscationFeature.ControlFlow => normalized is "controlflow" or "cf",
            ObfuscationFeature.Strings => normalized is "strings" or "stringencryption",
            ObfuscationFeature.Constants => normalized is "constants" or "constantencryption",
            ObfuscationFeature.Virtualization => normalized is "virtualization" or "virtualize" or "vm",
            ObfuscationFeature.AntiDecompiler => normalized is "antidecompiler" or "decompilerresistance",
            ObfuscationFeature.NativeOffload => normalized is "nativeoffload" or "offload",
            ObfuscationFeature.MethodEncryption => normalized is "methodencryption" or "encryptmethods",
            ObfuscationFeature.Pruning => normalized is "pruning" or "prune" or "pruneunusedmetadata",
            ObfuscationFeature.All => false,
            _ => false
        };
    }

    private static bool IsKnownFeature(string feature)
    {
        var normalized = Normalize(feature);
        return normalized is "all" or "renaming" or "rename" or "symbols"
            or "controlflow" or "cf"
            or "strings" or "stringencryption"
            or "constants" or "constantencryption"
            or "virtualization" or "virtualize" or "vm"
            or "antidecompiler" or "decompilerresistance"
            or "nativeoffload" or "offload"
            or "methodencryption" or "encryptmethods"
            or "pruning" or "prune" or "pruneunusedmetadata";
    }

    private static string Normalize(string feature) =>
        feature.Replace(" ", "", StringComparison.Ordinal)
               .Replace("-", "", StringComparison.Ordinal)
               .ToLowerInvariant();

    private static bool ShouldWarnUnknownFeature(string featureName, ICollection<string>? warnings) =>
        warnings != null && !IsAllFeature(featureName) && !IsKnownFeature(featureName);

    private static void NoteUnknownFeature(string featureName, string target, ICollection<string>? warnings)
    {
        if (!ShouldWarnUnknownFeature(featureName, warnings))
            return;
        var msg =
            $"Unknown ObfuscationAttribute Feature '{featureName}' on {target}; supported: all, renaming, controlflow, strings, constants, virtualization, antidecompiler, nativeoffload, methodencryption, pruning.";
        if (!warnings!.Contains(msg))
            warnings.Add(msg);
    }

    private static string Describe(IHasCustomAttribute provider) => provider switch
    {
        TypeDef t => t.FullName,
        IMemberDef m => m.FullName,
        _ => provider.GetType().Name
    };

    private static bool TryGetSymbolDirective(ISymbol symbol, ObfuscationFeature feature, out bool exclude, ICollection<string>? warnings)
    {
        exclude = false;
        var attributes = symbol.GetAttributes();
        if (attributes.IsEmpty)
            return false;

        bool? exact = null;
        bool? all = null;
        var found = false;
        string? target = null;
        foreach (var attr in attributes)
        {
            if (IsObfuscationAttributeClass(attr.AttributeClass))
            {
                found = true;
                var featureName = "all";
                var value = true;
                foreach (var named in attr.NamedArguments)
                {
                    if (named.Key == "Feature" && named.Value.Value is string s && !string.IsNullOrWhiteSpace(s))
                        featureName = s;
                    else if (named.Key == "Exclude" && named.Value.Value is bool b)
                        value = b;
                }

                if (ShouldWarnUnknownFeature(featureName, warnings))
                    NoteUnknownFeature(featureName, target ??= symbol.ToDisplayString(), warnings);

                if (IsAllFeature(featureName))
                    all = value;
                else if (MatchesFeature(featureName, feature))
                    exact = value;
            }
            else if (TryClassifyRoslynObfyAttribute(attr, feature, out var obfyExclude, out var isExact))
            {
                found = true;
                if (isExact)
                    exact = obfyExclude;
                else
                    all = obfyExclude;
            }
        }

        if (!found)
            return false;
        if (exact.HasValue)
        {
            exclude = exact.Value;
            return true;
        }
        if (all.HasValue)
        {
            exclude = all.Value;
            return true;
        }
        return false;
    }

    private static bool TryClassifyRoslynObfyAttribute(
        AttributeData attr,
        ObfuscationFeature requested,
        out bool exclude,
        out bool isExact)
    {
        exclude = false;
        isExact = true;

        var cls = attr.AttributeClass;
        if (cls is null)
            return false;

        var ns = cls.ContainingNamespace?.ToDisplayString();
        if (!string.Equals(ns, "Obfy.Attributes", StringComparison.Ordinal))
            return false;

        switch (cls.Name)
        {
            case "ObfyKeepAttribute":
                if (requested is ObfuscationFeature.Renaming or ObfuscationFeature.Pruning)
                {
                    exclude = true;
                    return true;
                }
                return false;

            case "ObfyRenameAttribute":
                if (requested == ObfuscationFeature.Renaming)
                {
                    exclude = ReadRoslynNamedBool(attr, "Exclude", defaultValue: true);
                    return true;
                }
                return false;

            case "ObfyExcludeAttribute":
                var exMask = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int em ? em : ~0;
                return TryMatchObfyFeatureMask(exMask, requested, excludeFlag: true, out exclude, out isExact);

            case "ObfyIncludeAttribute":
                var inMask = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int im ? im : ~0;
                return TryMatchObfyFeatureMask(inMask, requested, excludeFlag: false, out exclude, out isExact);

            case "ObfyVirtualizeAttribute" when requested == ObfuscationFeature.Virtualization:
            case "ObfyNativeOffloadAttribute" when requested == ObfuscationFeature.NativeOffload:
            case "ObfyEncryptMethodAttribute" when requested == ObfuscationFeature.MethodEncryption:
            case "ObfyEncryptStringsAttribute" when requested == ObfuscationFeature.Strings:
            case "ObfyControlFlowAttribute" when requested == ObfuscationFeature.ControlFlow:
                exclude = false;
                return true;

            default:
                return false;
        }
    }

    private static bool ReadRoslynNamedBool(AttributeData attr, string name, bool defaultValue)
    {
        foreach (var named in attr.NamedArguments)
        {
            if (named.Key == name && named.Value.Value is bool b)
                return b;
        }
        return defaultValue;
    }

    private static bool ReadSymbolApplyToMembers(INamedTypeSymbol type, ObfuscationFeature feature)
    {
        bool? exact = null;
        bool? all = null;
        foreach (var attr in type.GetAttributes())
        {
            if (IsObfuscationAttributeClass(attr.AttributeClass))
            {
                var featureName = "all";
                var apply = true;
                foreach (var named in attr.NamedArguments)
                {
                    if (named.Key == "Feature" && named.Value.Value is string s)
                        featureName = s;
                    else if (named.Key == "ApplyToMembers" && named.Value.Value is bool b)
                        apply = b;
                }

                if (IsAllFeature(featureName))
                    all = apply;
                else if (MatchesFeature(featureName, feature))
                    exact = apply;
            }
            else if (TryClassifyRoslynObfyAttribute(attr, feature, out _, out var isExact))
            {
                var apply = ReadRoslynNamedBool(attr, "ApplyToMembers", defaultValue: true);
                if (isExact)
                    exact = apply;
                else
                    all = apply;
            }
        }

        if (exact.HasValue)
            return exact.Value;
        if (all.HasValue)
            return all.Value;
        return true;
    }

    private static bool IsObfuscationAttributeClass(INamedTypeSymbol? type)
    {
        if (type == null)
            return false;
        if (type.Name != "ObfuscationAttribute")
            return false;
        var ns = type.ContainingNamespace?.ToDisplayString();
        return ns is "System.Reflection" or null or "";
    }
}

public enum ObfuscationFeature
{
    Renaming,
    ControlFlow,
    Strings,
    Constants,
    Virtualization,
    AntiDecompiler,
    NativeOffload,
    MethodEncryption,
    Pruning,
    All
}
