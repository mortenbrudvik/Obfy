using System.Buffers;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Shared helpers for assembly obfuscators (exclusions, compiler-generated detection, IL emit, pinned attribute names).
/// </summary>
public static class ObfuscatorHelpers
{
    private static readonly SearchValues<char> FullNameSeparators = SearchValues.Create("./+");

    public static bool MatchesPattern(string? value, string pattern) => WildcardMatcher.IsMatch(value, pattern);

    internal static bool HasFullNameSeparator(string pattern) =>
        pattern.AsSpan().IndexOfAny(FullNameSeparators) >= 0;

    /// <summary>
    /// Matches a type against an exclusion or inclusion pattern. Patterns without separators
    /// (<c>.</c>, <c>/</c>, <c>+</c>) match <see cref="TypeDef.Name"/> only; patterns with a
    /// separator also match <see cref="TypeDef.FullName"/> (normalizing dnlib nested <c>/</c>
    /// to <c>.</c> and <c>+</c>).
    /// </summary>
    public static bool MatchesTypePattern(TypeDef type, string pattern) =>
        MatchesTypeFullNamePattern(type.Name, type.FullName, pattern);

    internal static bool MatchesTypeFullNamePattern(string shortName, string fullNameWithSlashNested, string pattern)
    {
        if (MatchesPattern(shortName, pattern))
            return true;

        if (!HasFullNameSeparator(pattern))
            return false;

        if (MatchesPattern(fullNameWithSlashNested, pattern))
            return true;

        if (fullNameWithSlashNested.IndexOf('/') >= 0)
        {
            if (MatchesPattern(fullNameWithSlashNested.Replace('/', '.'), pattern))
                return true;
            if (MatchesPattern(fullNameWithSlashNested.Replace('/', '+'), pattern))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Matches an attribute type against an exclusion pattern.
    /// Accepts short names (<c>SerializableAttribute</c>), names without the Attribute suffix,
    /// and full names (<c>System.SerializableAttribute</c>).
    /// </summary>
    public static bool MatchesAttribute(string typeFullName, string pattern)
    {
        if (string.IsNullOrEmpty(typeFullName) || string.IsNullOrEmpty(pattern))
            return false;

        if (MatchesPattern(typeFullName, pattern))
            return true;

        var shortName = typeFullName;
        var lastDot = typeFullName.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < typeFullName.Length - 1)
            shortName = typeFullName[(lastDot + 1)..];

        if (MatchesPattern(shortName, pattern))
            return true;

        if (!pattern.EndsWith("Attribute", StringComparison.OrdinalIgnoreCase))
        {
            var withSuffix = pattern + "Attribute";
            if (MatchesPattern(typeFullName, withSuffix) || MatchesPattern(shortName, withSuffix))
                return true;
        }

        if (pattern.EndsWith("Attribute", StringComparison.OrdinalIgnoreCase))
        {
            var withoutSuffix = pattern[..^"Attribute".Length];
            if (HasNonWildcardChar(withoutSuffix) &&
                (MatchesPattern(typeFullName, withoutSuffix) || MatchesPattern(shortName, withoutSuffix)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNonWildcardChar(string pattern)
    {
        foreach (var ch in pattern)
        {
            if (ch is not ('*' or '?'))
                return true;
        }

        return false;
    }

    public static bool HasExcludedAttribute(IHasCustomAttribute provider, ExclusionRules exclusions)
    {
        if (exclusions.Attributes.Count == 0 || !provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            var fullName = attr.TypeFullName;
            if (exclusions.Attributes.Any(pattern => MatchesAttribute(fullName, pattern)))
                return true;
        }

        return false;
    }

    public static bool IsRuntimeHelper(TypeDef type)
    {
        var ns = type.Namespace?.String ?? "";
        return ns == "Obfy.Runtime" || ns.StartsWith("Obfy.Runtime.", StringComparison.Ordinal);
    }

    /// <summary>
    /// Detector/lookup attribute names that must survive symbol renaming.
    /// Watermark lives in <c>Obfy.Runtime</c>; decoys are injected in the global namespace.
    /// </summary>
    public static class PinnedAttributeNames
    {
        public const string Watermark = "WatermarkAttribute";
        public const string WatermarkNamespace = "Obfy.Runtime";
        public const string ConfusedBy = "ConfusedByAttribute";
        public const string Dotfuscator = "DotfuscatorAttribute";
    }

    /// <summary>
    /// Attribute types whose names are a public contract (de4dot decoys, watermark lookup).
    /// Symbol renaming must leave the type name, members, and namespace intact.
    /// Matched by full identity: global <c>ConfusedByAttribute</c>/<c>DotfuscatorAttribute</c>,
    /// and <c>Obfy.Runtime.WatermarkAttribute</c>. A user type with the same simple name in
    /// another namespace is not pinned.
    /// </summary>
    public static bool IsPinnedAttributeType(TypeDef type)
    {
        var name = type.Name?.String ?? "";
        var ns = type.Namespace?.String ?? "";
        if (name is PinnedAttributeNames.ConfusedBy or PinnedAttributeNames.Dotfuscator)
            return ns.Length == 0;

        return name == PinnedAttributeNames.Watermark &&
               ns == PinnedAttributeNames.WatermarkNamespace;
    }

    public static bool IsRuntimeOrExcluded(TypeDef type, ExclusionRules exclusions) =>
        IsRuntimeHelper(type) || IsExcluded(type, exclusions);

    public static bool IsExcluded(TypeDef type, ExclusionRules exclusions)
    {
        if (exclusions.Namespaces.Any(n => MatchesPattern(type.Namespace, n)))
            return true;

        if (exclusions.Types.Any(t => MatchesTypePattern(type, t)))
            return true;

        return HasExcludedAttribute(type, exclusions);
    }

    public static bool MethodMatchesExclusion(MethodDef method, ExclusionRules exclusions) =>
        exclusions.Methods.Any(m => MatchesPattern(method.Name, m));

    /// <summary>
    /// Returns the module <c>.cctor</c>, creating the global type and initializer if needed.
    /// When <paramref name="requireBody"/> is true, throws if an existing initializer has no IL.
    /// </summary>
    public static MethodDef FindOrCreateModuleInitializer(ModuleDef module, bool requireBody = false)
    {
        var globalType = module.GlobalType;
        if (globalType == null)
        {
            globalType = new TypeDefUser("", "<Module>", null)
            {
                Attributes = TypeAttributes.NotPublic
            };
            module.Types.Insert(0, globalType);
        }

        var cctor = globalType.Methods.FirstOrDefault(m => m.IsStaticConstructor || m.Name == ".cctor");
        if (cctor != null)
        {
            if (requireBody && cctor.Body is null)
            {
                throw new InvalidOperationException(
                    "Cannot inject runtime helper: module initializer has no IL body (native or abstract .cctor).");
            }

            return cctor;
        }

        cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctor.Body = body;
        globalType.Methods.Add(cctor);
        return cctor;
    }

    public static bool IsComVisibleTrue(IHasCustomAttribute provider)
    {
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            if (!attr.TypeFullName.EndsWith("ComVisibleAttribute", StringComparison.Ordinal))
                continue;
            if (attr.ConstructorArguments.Count == 0)
                continue;
            if (attr.ConstructorArguments[0].Value is bool visible && visible)
                return true;
        }

        return false;
    }

    internal static bool IsExternallyVisible(TypeDef? type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (current.DeclaringType == null)
                return current.IsPublic;

            if (!current.IsNestedPublic && !current.IsNestedFamily && !current.IsNestedFamilyOrAssembly)
                return false;
        }

        return false;
    }

    internal static bool IsExternallyVisible(MethodDef? method) =>
        method != null &&
        (method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly) &&
        IsExternallyVisible(method.DeclaringType);

    internal static bool IsExternallyVisible(FieldDef field) =>
        (field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly) &&
        IsExternallyVisible(field.DeclaringType);

    internal static bool IsDelegateType(TypeDef? type)
    {
        if (type is null)
            return false;

        var visited = new HashSet<TypeDef>();
        ITypeDefOrRef? current = type.BaseType;
        while (current is not null)
        {
            var unwrapped = current switch
            {
                TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } => generic.TypeDefOrRef,
                TypeSpec { TypeSig: ClassOrValueTypeSig plain } => plain.TypeDefOrRef,
                _ => current
            };
            var fullName = unwrapped?.FullName;
            if (fullName is "System.Delegate" or "System.MulticastDelegate")
                return true;

            var resolved = unwrapped?.ResolveTypeDef();
            if (resolved is null || !visited.Add(resolved))
                break;

            current = resolved.BaseType;
        }

        return false;
    }

    internal static TypeSig? SubstituteTypeArgs(TypeSig? sig, IList<TypeSig> typeArguments)
    {
        switch (sig)
        {
            case null:
                return null;
            case GenericVar variable:
                return variable.Number < typeArguments.Count ? typeArguments[(int)variable.Number] : sig;
            case GenericInstSig generic:
                return new GenericInstSig(
                    generic.GenericType,
                    generic.GenericArguments.Select(argument => SubstituteTypeArgs(argument, typeArguments)!).ToArray());
            case SZArraySig array:
                return new SZArraySig(SubstituteTypeArgs(array.Next, typeArguments));
            case ArraySig array:
                return new ArraySig(SubstituteTypeArgs(array.Next, typeArguments), array.Rank, array.Sizes, array.LowerBounds);
            case PtrSig pointer:
                return new PtrSig(SubstituteTypeArgs(pointer.Next, typeArguments));
            case ByRefSig byRef:
                return new ByRefSig(SubstituteTypeArgs(byRef.Next, typeArguments));
            case PinnedSig pinned:
                return new PinnedSig(SubstituteTypeArgs(pinned.Next, typeArguments));
            case CModReqdSig required:
                return new CModReqdSig(required.Modifier, SubstituteTypeArgs(required.Next, typeArguments));
            case CModOptSig optional:
                return new CModOptSig(optional.Modifier, SubstituteTypeArgs(optional.Next, typeArguments));
            default:
                return sig;
        }
    }

    internal static MethodSig SubstituteMethodArgs(MethodSig sig, IList<TypeSig> typeArguments) =>
        new(
            sig.CallingConvention,
            sig.GenParamCount,
            SubstituteTypeArgs(sig.RetType, typeArguments),
            sig.Params.Select(parameter => SubstituteTypeArgs(parameter, typeArguments)!).ToList());

    internal sealed class InterfaceInstantiationComparer : IEqualityComparer<(TypeDef Type, IList<TypeSig>? Arguments)>
    {
        public static readonly InterfaceInstantiationComparer Instance = new();

        public bool Equals((TypeDef Type, IList<TypeSig>? Arguments) x, (TypeDef Type, IList<TypeSig>? Arguments) y)
        {
            if (!ReferenceEquals(x.Type, y.Type))
                return false;

            var countX = x.Arguments?.Count ?? 0;
            var countY = y.Arguments?.Count ?? 0;
            if (countX != countY)
                return false;

            var comparer = new SigComparer();
            for (var i = 0; i < countX; i++)
            {
                if (!comparer.Equals(x.Arguments![i], y.Arguments![i]))
                    return false;
            }

            return true;
        }

        public int GetHashCode((TypeDef Type, IList<TypeSig>? Arguments) obj)
        {
            var hash = new HashCode();
            hash.Add(obj.Type);
            if (obj.Arguments is not null)
            {
                var comparer = new SigComparer();
                foreach (var arg in obj.Arguments)
                    hash.Add(comparer.GetHashCode(arg));
            }

            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// Heuristic for XAML-bindable types: name ends with ViewModel or View (ordinal-ignore-case,
    /// so Overview/Preview and mixed-case suffixes still match), an interface name contains INotifyPropertyChanged, a field type is
    /// DependencyProperty, or a resolvable base name contains DependencyObject. Framework WPF
    /// bases often fail <c>ResolveTypeDef()</c> and fall through to the suffix checks.
    /// </summary>
    public static bool LooksLikeXamlBindable(TypeDef type)
    {
        var name = type.Name.String;
        if (name.EndsWith("ViewModel", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("View", StringComparison.OrdinalIgnoreCase))
            return true;

        if (type.Interfaces.Any(i => i.Interface.Name.Contains("INotifyPropertyChanged")))
            return true;

        for (var current = type; current != null; current = current.BaseType?.ResolveTypeDef())
        {
            if (current.Name.Contains("DependencyObject"))
                return true;
            if (current.Fields.Any(f => f.FieldType?.TypeName == "DependencyProperty"))
                return true;
        }

        return false;
    }

    public static bool IsPrefix(Instruction instruction) =>
        instruction.OpCode.FlowControl == FlowControl.Meta;

    public static bool IsCompilerGenerated(TypeDef type)
    {
        if (type.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
            return true;

        var name = type.Name.String;
        if (name.StartsWith('<') || name.Contains(">d__") || name.Contains(">c__") ||
            name.Contains("<>c") || name.Contains("DisplayClass"))
            return true;

        if (type.Interfaces.Any(i => i.Interface.FullName == "System.Runtime.CompilerServices.IAsyncStateMachine"))
            return true;

        return false;
    }

    public static bool IsCompilerGeneratedMethod(MethodDef method)
    {
        if (method.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
            return true;

        var name = method.Name.String;
        if (name.StartsWith('<') || name.Contains(">b__") || name.Contains(">g__"))
            return true;

        return false;
    }

    public static void SetLdcI4(Instruction instruction, int value)
    {
        switch (value)
        {
            case -1:
                instruction.OpCode = OpCodes.Ldc_I4_M1;
                instruction.Operand = null;
                break;
            case 0:
                instruction.OpCode = OpCodes.Ldc_I4_0;
                instruction.Operand = null;
                break;
            case 1:
                instruction.OpCode = OpCodes.Ldc_I4_1;
                instruction.Operand = null;
                break;
            case 2:
                instruction.OpCode = OpCodes.Ldc_I4_2;
                instruction.Operand = null;
                break;
            case 3:
                instruction.OpCode = OpCodes.Ldc_I4_3;
                instruction.Operand = null;
                break;
            case 4:
                instruction.OpCode = OpCodes.Ldc_I4_4;
                instruction.Operand = null;
                break;
            case 5:
                instruction.OpCode = OpCodes.Ldc_I4_5;
                instruction.Operand = null;
                break;
            case 6:
                instruction.OpCode = OpCodes.Ldc_I4_6;
                instruction.Operand = null;
                break;
            case 7:
                instruction.OpCode = OpCodes.Ldc_I4_7;
                instruction.Operand = null;
                break;
            case 8:
                instruction.OpCode = OpCodes.Ldc_I4_8;
                instruction.Operand = null;
                break;
            default:
                if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
                {
                    instruction.OpCode = OpCodes.Ldc_I4_S;
                    instruction.Operand = (sbyte)value;
                }
                else
                {
                    instruction.OpCode = OpCodes.Ldc_I4;
                    instruction.Operand = value;
                }
                break;
        }
    }
}
