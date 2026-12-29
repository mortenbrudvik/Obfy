using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Evaluates metadata-aware <see cref="MemberSelectorRule"/> predicates against dnlib metadata
/// (<see cref="TypeDef"/>, <see cref="IMemberDef"/>) and Roslyn symbols (<see cref="ISymbol"/>).
/// </summary>
internal static class MemberRuleEvaluator
{
    public static bool RuleAppliesToFeature(MemberSelectorRule rule, ObfuscationFeature requested)
    {
        if (rule.Features is null || rule.Features.Count == 0)
            return true;

        foreach (var raw in rule.Features)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var norm = NormalizeFeature(raw);
            if (norm == "all")
                return true;

            if (requested == ObfuscationFeature.All)
                return false;

            if (MatchesNormalizedFeature(norm, requested))
                return true;
        }

        return false;
    }

    public static bool MatchesAnyRule(
        TypeDef type,
        IReadOnlyList<MemberSelectorRule>? rules,
        ObfuscationFeature feature,
        bool allowMemberOnlyPredicates = false)
    {
        if (rules is null || rules.Count == 0)
            return false;

        foreach (var rule in rules)
        {
            if (rule is null || !rule.HasAnyPredicate)
                continue;
            if (!RuleAppliesToFeature(rule, feature))
                continue;

            if (allowMemberOnlyPredicates && rule.HasMemberOnlyPredicate)
            {
                if (MatchesTypePredicates(type, rule) && AnyMemberMatches(type, rule))
                    return true;
                continue;
            }

            if (rule.HasMemberOnlyPredicate)
                continue;

            if (MatchesTypePredicates(type, rule))
                return true;
        }

        return false;
    }

    public static bool MatchesAnyRule(
        IMemberDef member,
        IReadOnlyList<MemberSelectorRule>? rules,
        ObfuscationFeature feature)
    {
        if (rules is null || rules.Count == 0)
            return false;

        if (member is TypeDef type)
            return MatchesAnyRule(type, rules, feature);

        var declaringType = member.DeclaringType;
        if (declaringType is null)
            return false;

        foreach (var rule in rules)
        {
            if (rule is null || !rule.HasAnyPredicate)
                continue;
            if (!RuleAppliesToFeature(rule, feature))
                continue;

            if (MatchesMember(declaringType, member, rule))
                return true;
        }

        return false;
    }

    public static bool MatchesAnyRule(
        ISymbol symbol,
        IReadOnlyList<MemberSelectorRule>? rules,
        ObfuscationFeature feature)
    {
        if (rules is null || rules.Count == 0)
            return false;

        foreach (var rule in rules)
        {
            if (rule is null || !rule.HasAnyPredicate)
                continue;
            if (!RuleAppliesToFeature(rule, feature))
                continue;

            if (MatchesSymbol(symbol, rule))
                return true;
        }

        return false;
    }

    private static bool AnyMemberMatches(TypeDef type, MemberSelectorRule rule)
    {
        foreach (var m in type.Methods)
        {
            if (MatchesMemberPredicates(m, rule))
                return true;
        }
        foreach (var f in type.Fields)
        {
            if (MatchesMemberPredicates(f, rule))
                return true;
        }
        foreach (var p in type.Properties)
        {
            if (MatchesMemberPredicates(p, rule))
                return true;
        }
        foreach (var e in type.Events)
        {
            if (MatchesMemberPredicates(e, rule))
                return true;
        }
        return false;
    }

    private static bool MatchesMember(TypeDef declaringType, IMemberDef member, MemberSelectorRule rule)
    {
        // Type-level predicates (namespace, type, inheritsFrom, implements) check declaringType.
        if (!string.IsNullOrWhiteSpace(rule.Namespace) && !MatchesNamespace(declaringType, rule.Namespace!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.Type) && !MatchesTypePattern(declaringType, rule.Type!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.InheritsFrom) && !InheritsFrom(declaringType, rule.InheritsFrom!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.Implements) && !Implements(declaringType, rule.Implements!))
            return false;

        // Attribute predicate matches either the member itself or its declaring type.
        if (!string.IsNullOrWhiteSpace(rule.HasAttribute) &&
            !HasMatchingAttribute(member, rule.HasAttribute!) &&
            !HasMatchingAttribute(declaringType, rule.HasAttribute!))
        {
            return false;
        }

        // Visibility checks the member (and declaring type accessibility when Public).
        if (!string.IsNullOrWhiteSpace(rule.Visibility) && !MatchesMemberVisibility(member, rule.Visibility!))
            return false;

        return MatchesMemberPredicates(member, rule);
    }

    private static bool MatchesMemberPredicates(IMemberDef member, MemberSelectorRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.Member) &&
            !ObfuscatorHelpers.MatchesPattern(member.Name?.String ?? string.Empty, rule.Member!))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.ReturnType))
        {
            var retType = GetMemberTypeSig(member);
            if (retType is null || !MatchesTypeSig(retType, rule.ReturnType!))
                return false;
        }

        return true;
    }

    private static bool MatchesTypePredicates(TypeDef type, MemberSelectorRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.Namespace) && !MatchesNamespace(type, rule.Namespace!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.Type) && !MatchesTypePattern(type, rule.Type!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.InheritsFrom) && !InheritsFrom(type, rule.InheritsFrom!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.Implements) && !Implements(type, rule.Implements!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.HasAttribute) && !HasMatchingAttribute(type, rule.HasAttribute!))
            return false;
        if (!string.IsNullOrWhiteSpace(rule.Visibility) && !MatchesTypeVisibility(type, rule.Visibility!))
            return false;
        return true;
    }

    private static bool MatchesNamespace(TypeDef type, string pattern)
    {
        for (var cur = type; cur is not null; cur = cur.DeclaringType)
        {
            var ns = cur.Namespace?.String ?? string.Empty;
            if (!string.IsNullOrEmpty(ns) && ObfuscatorHelpers.MatchesPattern(ns, pattern))
                return true;
        }
        return false;
    }

    private static bool MatchesTypePattern(TypeDef type, string pattern) =>
        ObfuscatorHelpers.MatchesTypePattern(type, pattern);

    private static bool HasMatchingAttribute(IHasCustomAttribute provider, string pattern)
    {
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            if (ObfuscatorHelpers.MatchesAttribute(attr.TypeFullName, pattern))
                return true;
        }
        return false;
    }

    private static bool InheritsFrom(TypeDef type, string pattern)
    {
        var visited = new HashSet<TypeDef>();
        var current = type;
        while (current is not null && visited.Add(current))
        {
            var baseRef = current.BaseType;
            if (baseRef is null)
                break;

            if (MatchesTypeRefName(baseRef, pattern))
                return true;

            current = TryResolveTypeDef(baseRef);
        }

        return false;
    }

    private static bool Implements(TypeDef type, string pattern)
    {
        var visited = new HashSet<TypeDef>();
        var current = type;
        while (current is not null && visited.Add(current))
        {
            if (current.HasInterfaces)
            {
                foreach (var impl in current.Interfaces)
                {
                    if (MatchesTypeRefName(impl.Interface, pattern))
                        return true;
                }
            }

            current = current.BaseType is null ? null : TryResolveTypeDef(current.BaseType);
        }

        return false;
    }

    private static bool MatchesTypeRefName(ITypeDefOrRef typeRef, string pattern)
    {
        var fullName = StripGenericArgs(typeRef.FullName);
        if (ObfuscatorHelpers.MatchesPattern(fullName, pattern))
            return true;

        var simple = SimpleName(fullName);
        return ObfuscatorHelpers.MatchesPattern(simple, pattern);
    }

    private static bool MatchesTypeSig(TypeSig sig, string pattern)
    {
        var fullName = StripGenericArgs(sig.FullName);
        if (ObfuscatorHelpers.MatchesPattern(fullName, pattern))
            return true;

        return ObfuscatorHelpers.MatchesPattern(SimpleName(fullName), pattern);
    }

    private static TypeSig? GetMemberTypeSig(IMemberDef member) => member switch
    {
        MethodDef m => m.ReturnType,
        FieldDef f => f.FieldType,
        PropertyDef p => p.PropertySig?.RetType,
        EventDef e => e.EventType?.ToTypeSig(),
        _ => null
    };

    private static TypeDef? TryResolveTypeDef(ITypeDefOrRef typeRef)
    {
        if (typeRef is TypeDef td)
            return td;
        if (typeRef is TypeSpec ts && ts.TypeSig is GenericInstSig gis)
            typeRef = gis.GenericType.TypeDefOrRef;
        try
        {
            return typeRef.ResolveTypeDef();
        }
        catch
        {
            return null;
        }
    }

    private static bool MatchesTypeVisibility(TypeDef type, string visibility)
    {
        var isPublic = IsEffectivelyPublic(type);
        var isPrivate = type.IsNestedPrivate;
        var isProtected = type.IsNestedFamily || type.IsNestedFamilyOrAssembly;
        var isInternal = !isPublic && !isPrivate && !isProtected;

        return MatchVisibilityToken(visibility, isPublic, isInternal, isProtected, isPrivate);
    }

    private static bool MatchesMemberVisibility(IMemberDef member, string visibility)
    {
        bool isPublic, isPrivate, isProtected, isInternal;
        var parentPublic = member.DeclaringType is null || IsEffectivelyPublic(member.DeclaringType);

        switch (member)
        {
            case MethodDef m:
                isPublic = parentPublic && m.IsPublic;
                isPrivate = m.IsPrivate;
                isProtected = m.IsFamily || m.IsFamilyOrAssembly;
                isInternal = !isPublic && !isPrivate && !isProtected;
                break;
            case FieldDef f:
                isPublic = parentPublic && f.IsPublic;
                isPrivate = f.IsPrivate;
                isProtected = f.IsFamily || f.IsFamilyOrAssembly;
                isInternal = !isPublic && !isPrivate && !isProtected;
                break;
            case PropertyDef p:
                var acc = p.GetMethod ?? p.SetMethod;
                isPublic = parentPublic && (acc?.IsPublic == true);
                isPrivate = acc?.IsPrivate == true;
                isProtected = acc is not null && (acc.IsFamily || acc.IsFamilyOrAssembly);
                isInternal = !isPublic && !isPrivate && !isProtected;
                break;
            case EventDef e:
                var eAcc = e.AddMethod ?? e.RemoveMethod;
                isPublic = parentPublic && (eAcc?.IsPublic == true);
                isPrivate = eAcc?.IsPrivate == true;
                isProtected = eAcc is not null && (eAcc.IsFamily || eAcc.IsFamilyOrAssembly);
                isInternal = !isPublic && !isPrivate && !isProtected;
                break;
            default:
                return false;
        }

        return MatchVisibilityToken(visibility, isPublic, isInternal, isProtected, isPrivate);
    }

    private static bool IsEffectivelyPublic(TypeDef type)
    {
        for (var cur = type; cur is not null; cur = cur.DeclaringType)
        {
            if (cur.DeclaringType is null)
                return cur.IsPublic;
            if (!cur.IsNestedPublic && !cur.IsNestedFamily && !cur.IsNestedFamilyOrAssembly)
                return false;
        }
        return false;
    }

    private static bool MatchVisibilityToken(string token, bool isPublic, bool isInternal, bool isProtected, bool isPrivate) =>
        token.Trim().ToLowerInvariant() switch
        {
            "public" => isPublic,
            "internal" => isInternal,
            "protected" => isProtected,
            "private" => isPrivate,
            "nonpublic" or "non-public" => !isPublic,
            _ => false
        };

    private static bool MatchesSymbol(ISymbol symbol, MemberSelectorRule rule)
    {
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null)
            return false;

        if (symbol is INamedTypeSymbol && rule.HasMemberOnlyPredicate)
            return false;

        if (!string.IsNullOrWhiteSpace(rule.Namespace))
        {
            var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            if (!ObfuscatorHelpers.MatchesPattern(ns, rule.Namespace!))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Type))
        {
            var full = type.ToDisplayString();
            if (!ObfuscatorHelpers.MatchesPattern(full, rule.Type!) &&
                !ObfuscatorHelpers.MatchesPattern(type.Name, rule.Type!))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.InheritsFrom))
        {
            var hit = false;
            for (var b = type.BaseType; b is not null; b = b.BaseType)
            {
                var full = StripGenericArgs(b.ToDisplayString());
                if (ObfuscatorHelpers.MatchesPattern(full, rule.InheritsFrom!) ||
                    ObfuscatorHelpers.MatchesPattern(b.Name, rule.InheritsFrom!))
                {
                    hit = true;
                    break;
                }
            }
            if (!hit)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Implements))
        {
            var hit = type.AllInterfaces.Any(i =>
                ObfuscatorHelpers.MatchesPattern(StripGenericArgs(i.ToDisplayString()), rule.Implements!) ||
                ObfuscatorHelpers.MatchesPattern(i.Name, rule.Implements!));
            if (!hit)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.HasAttribute))
        {
            bool SymHasAttr(ISymbol s) => s.GetAttributes().Any(a =>
                a.AttributeClass is not null &&
                ObfuscatorHelpers.MatchesAttribute(a.AttributeClass.ToDisplayString(), rule.HasAttribute!));
            if (!SymHasAttr(symbol) && !SymHasAttr(type))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Visibility))
        {
            var acc = symbol.DeclaredAccessibility;
            var isPublic = acc == Accessibility.Public;
            var isInternal = acc is Accessibility.Internal or Accessibility.ProtectedAndInternal;
            var isProtected = acc is Accessibility.Protected or Accessibility.ProtectedOrInternal;
            var isPrivate = acc == Accessibility.Private;
            if (!MatchVisibilityToken(rule.Visibility!, isPublic, isInternal, isProtected, isPrivate))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Member) &&
            !ObfuscatorHelpers.MatchesPattern(symbol.Name, rule.Member!))
            return false;

        if (!string.IsNullOrWhiteSpace(rule.ReturnType))
        {
            var ret = symbol switch
            {
                IMethodSymbol m => m.ReturnType,
                IFieldSymbol f => f.Type,
                IPropertySymbol p => p.Type,
                IEventSymbol e => e.Type,
                _ => null
            };
            if (ret is null)
                return false;
            var full = StripGenericArgs(ret.ToDisplayString());
            if (!ObfuscatorHelpers.MatchesPattern(full, rule.ReturnType!) &&
                !ObfuscatorHelpers.MatchesPattern(ret.Name, rule.ReturnType!))
                return false;
        }

        return true;
    }

    private static string StripGenericArgs(string fullName)
    {
        var lt = fullName.IndexOf('<');
        if (lt > 0)
            return fullName[..lt];
        var lb = fullName.IndexOf('[');
        if (lb > 0 && lb + 1 < fullName.Length && fullName[lb + 1] != ']' && fullName[lb + 1] != ',')
            return fullName[..lb];
        return fullName;
    }

    private static string SimpleName(string fullName)
    {
        var sep = Math.Max(fullName.LastIndexOf('.'), Math.Max(fullName.LastIndexOf('+'), fullName.LastIndexOf('/')));
        return sep >= 0 ? fullName[(sep + 1)..] : fullName;
    }

    private static string NormalizeFeature(string feature) =>
        feature.Replace(" ", "", StringComparison.Ordinal)
               .Replace("-", "", StringComparison.Ordinal)
               .ToLowerInvariant();

    private static bool MatchesNormalizedFeature(string norm, ObfuscationFeature requested) => requested switch
    {
        ObfuscationFeature.Renaming => norm is "renaming" or "rename" or "symbols",
        ObfuscationFeature.ControlFlow => norm is "controlflow" or "cf",
        ObfuscationFeature.Strings => norm is "strings" or "stringencryption",
        ObfuscationFeature.Constants => norm is "constants" or "constantencryption",
        ObfuscationFeature.Virtualization => norm is "virtualization" or "virtualize" or "vm",
        ObfuscationFeature.AntiDecompiler => norm is "antidecompiler" or "decompilerresistance",
        ObfuscationFeature.NativeOffload => norm is "nativeoffload" or "offload",
        ObfuscationFeature.MethodEncryption => norm is "methodencryption" or "encryptmethods",
        ObfuscationFeature.Pruning => norm is "pruning" or "prune" or "pruneunusedmetadata",
        _ => false
    };
}
