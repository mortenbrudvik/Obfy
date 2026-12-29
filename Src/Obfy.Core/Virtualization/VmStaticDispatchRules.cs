using dnlib.DotNet;

namespace Obfy.Core.Virtualization;

/// <summary>
/// Shared accessibility and value-kind classification rules used by <see cref="VmEncoder"/>
/// and <see cref="VmImporter"/> to decide which members and types can be statically dispatched
/// from <c>Obfy.Runtime.Vm</c> without reflection.
/// </summary>
internal static class VmStaticDispatchRules
{
    public const byte VmKindVoid = 0;
    public const byte VmKindBool = 1;
    public const byte VmKindChar = 2;
    public const byte VmKindI1 = 3;
    public const byte VmKindU1 = 4;
    public const byte VmKindI2 = 5;
    public const byte VmKindU2 = 6;
    public const byte VmKindI4 = 7;
    public const byte VmKindU4 = 8;
    public const byte VmKindI8 = 9;
    public const byte VmKindU8 = 10;
    public const byte VmKindR4 = 11;
    public const byte VmKindR8 = 12;
    public const byte VmKindRef = 13;
    public const byte VmKindStruct = 14;
    public const byte VmKindNativeInt = 15;
    public const byte VmKindByRefFlag = 0x80;
    public const byte VmKindValueMask = 0x0F;
    public const byte VmKindUnknown = 0xFF;

    internal static bool IsNullableSig(TypeSig? sig) =>
        sig?.RemovePinnedAndModifiers() is GenericInstSig generic &&
        string.Equals(generic.GenericType?.TypeDefOrRef?.FullName, NullableFullName, StringComparison.Ordinal);

    internal static bool IsNullableTypeDefOrRef(ITypeDefOrRef? type) =>
        type switch
        {
            null => false,
            TypeSpec spec => IsNullableSig(spec.TypeSig),
            _ => string.Equals(type.FullName, NullableFullName, StringComparison.Ordinal)
        };

    internal static bool IsUIntPtrSig(TypeSig? sig)
    {
        var unwrapped = sig?.RemovePinnedAndModifiers();
        if (unwrapped is null)
            return false;
        if (unwrapped.ElementType == ElementType.U)
            return true;
        return unwrapped is TypeDefOrRefSig tdr &&
               string.Equals(tdr.TypeDefOrRef?.FullName, "System.UIntPtr", StringComparison.Ordinal);
    }

    internal static bool IsUIntPtrTypeDefOrRef(ITypeDefOrRef? type) =>
        type is not null && (string.Equals(type.FullName, "System.UIntPtr", StringComparison.Ordinal) ||
                             (type is TypeSpec ts && IsUIntPtrSig(ts.TypeSig)));

    private const string IsByRefLikeAttribute = "System.Runtime.CompilerServices.IsByRefLikeAttribute";
    private const string NullableFullName = "System.Nullable`1";

    private static readonly HashSet<string> KnownFrameworkNonRefStructNames = new(StringComparer.Ordinal)
    {
        "System.DateTime",
        "System.DateTimeOffset",
        "System.TimeSpan",
        "System.Guid",
        "System.Decimal",
        "System.Index",
        "System.Range",
        "System.HashCode",
        "System.DateOnly",
        "System.TimeOnly",
        "System.Threading.CancellationToken",
        "System.ValueTuple",
        "System.ValueTuple`1",
        "System.ValueTuple`2",
        "System.ValueTuple`3",
        "System.ValueTuple`4",
        "System.ValueTuple`5",
        "System.ValueTuple`6",
        "System.ValueTuple`7",
        "System.ValueTuple`8",
        "System.Collections.Generic.KeyValuePair`2",
        "System.Collections.Generic.List`1/Enumerator",
        "System.Collections.Generic.List`1+Enumerator",
        "System.Collections.Generic.Dictionary`2/Enumerator",
        "System.Collections.Generic.Dictionary`2+Enumerator",
        "System.Collections.Generic.Dictionary`2/KeyCollection/Enumerator",
        "System.Collections.Generic.Dictionary`2/KeyCollection+Enumerator",
        "System.Collections.Generic.Dictionary`2/ValueCollection/Enumerator",
        "System.Collections.Generic.Dictionary`2/ValueCollection+Enumerator"
    };

    private static readonly HashSet<string> KnownFrameworkReferenceClassNames = new(StringComparer.Ordinal)
    {
        "System.Object",
        "System.String",
        "System.Exception",
        "System.SystemException",
        "System.InvalidOperationException",
        "System.ArgumentException",
        "System.ArgumentNullException",
        "System.ArgumentOutOfRangeException",
        "System.NotSupportedException",
        "System.NotImplementedException",
        "System.IndexOutOfRangeException",
        "System.NullReferenceException",
        "System.FormatException",
        "System.OverflowException",
        "System.TimeoutException",
        "System.Text.StringBuilder",
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.IO.MemoryStream"
    };

    public const byte VmTypeI4 = 0;
    public const byte VmTypeI8 = 1;
    public const byte VmTypeR4 = 2;
    public const byte VmTypeR8 = 3;
    public const byte VmTypeO = 4;

    public static bool CanStaticDispatchMethod(IMethod method, bool isNewobj, ModuleDef dest)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(dest);

        var baseMethod = method is MethodSpec ms ? ms.Method : method;
        if (baseMethod is null || method.MethodSig is not { } sig)
            return false;
        if (HasOpenGenericMember(method) || sig.ExplicitThis)
            return false;
        if ((sig.CallingConvention & CallingConvention.Mask) == CallingConvention.VarArg ||
            (sig.ParamsAfterSentinel is not null && sig.ParamsAfterSentinel.Count > 0))
            return false;

        if (isNewobj)
        {
            if (method.Name != ".ctor")
                return false;
        }
        else if (method.Name == ".ctor")
        {
            // Calling .ctor via OpCodes.Call is valid only on a value type (e.g. ldloca s; call S..ctor(...)).
            if (method.DeclaringType is null ||
                !TryClassifyTypeDefOrRef(method.DeclaringType, dest, out var declKind, out var declIsValueType, out _) ||
                !declIsValueType ||
                declKind == VmKindVoid)
            {
                return false;
            }
        }

        if (!IsAccessibleType(method.DeclaringType, dest))
            return false;

        if (isNewobj)
        {
            if (method.DeclaringType is null)
                return false;

            if (TryClassifyTypeDefOrRef(method.DeclaringType, dest, out var newobjKind, out _, out _))
            {
                if ((newobjKind & VmKindByRefFlag) != 0 || newobjKind == VmKindVoid)
                    return false;
            }
            else if (!IsProvablyReferenceClass(method.DeclaringType))
            {
                return false;
            }
        }

        if (method is MethodSpec spec && spec.GenericInstMethodSig is { } methodGenSig)
        {
            foreach (var genArg in methodGenSig.GenericArguments)
            {
                if (!IsAccessibleTypeSig(genArg, dest))
                    return false;
            }
        }

        var resolved = baseMethod as MethodDef ?? baseMethod.ResolveMethodDef();
        if (resolved is not null)
        {
            if (!IsAccessibleMethodDef(resolved, dest))
                return false;
        }
        else if (baseMethod.DeclaringType is TypeDef)
        {
            return false;
        }

        if (!isNewobj)
        {
            var retSig = ResolveMemberTypeSig(sig.RetType, method);
            if (retSig?.RemovePinnedAndModifiers()?.ElementType == ElementType.ByRef)
                return false;
            if (!IsAccessibleTypeSig(retSig, dest))
                return false;
            if (!TryClassifyTypeSig(retSig, dest, out _, out _, out _))
                return false;
        }

        foreach (var param in sig.Params)
        {
            var paramSig = ResolveMemberTypeSig(param, method);
            if (!IsAccessibleTypeSig(paramSig, dest))
                return false;
            if (!TryClassifyTypeSig(paramSig, dest, out _, out _, out _))
                return false;
        }

        return true;
    }

    public static bool CanStaticDispatchField(IField field, bool forWrite, ModuleDef dest)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(dest);

        if (field.FieldSig?.Type is not { } fieldType || HasOpenGenericMember(field))
            return false;

        if (!IsAccessibleType(field.DeclaringType, dest))
            return false;

        var resolved = field as FieldDef ?? field.ResolveFieldDef();
        if (resolved is not null)
        {
            if (resolved.IsLiteral || (forWrite && resolved.IsInitOnly))
                return false;
            if (!IsAccessibleFieldDef(resolved, dest))
                return false;
        }
        else if (field.DeclaringType is TypeDef)
        {
            return false;
        }

        var resolvedFieldType = ResolveMemberTypeSig(fieldType, field.DeclaringType);
        if (resolvedFieldType?.RemovePinnedAndModifiers()?.ElementType == ElementType.ByRef)
            return false;
        return IsAccessibleTypeSig(resolvedFieldType, dest) &&
               TryClassifyTypeSig(resolvedFieldType, dest, out _, out _, out _);
    }

    public static TypeSig? ResolveMemberTypeSig(TypeSig? sig, IMethod method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var typeArgs = (method.DeclaringType as TypeSpec)?.TypeSig?.RemovePinnedAndModifiers() is GenericInstSig gen
            ? gen.GenericArguments
            : null;
        var methodArgs = (method as MethodSpec)?.GenericInstMethodSig?.GenericArguments;
        return TrySubstituteTypeSig(sig, typeArgs, methodArgs, out var resolved) ? resolved : null;
    }

    public static TypeSig? ResolveMemberTypeSig(TypeSig? sig, ITypeDefOrRef? declaringType)
    {
        if (sig is null)
            return null;

        var typeArgs = (declaringType as TypeSpec)?.TypeSig?.RemovePinnedAndModifiers() is GenericInstSig gen
            ? gen.GenericArguments
            : null;
        return TrySubstituteTypeSig(sig, typeArgs, methodArgs: null, out var resolved) ? resolved : null;
    }

    private static bool TrySubstituteTypeSig(
        TypeSig? sig,
        IList<TypeSig>? typeArgs,
        IList<TypeSig>? methodArgs,
        out TypeSig? result)
    {
        result = sig?.RemovePinnedAndModifiers();
        if (result is null)
            return false;

        switch (result)
        {
            case GenericVar gv:
                if (typeArgs is null || gv.Number >= typeArgs.Count)
                {
                    result = null;
                    return false;
                }
                result = typeArgs[(int)gv.Number]?.RemovePinnedAndModifiers();
                return result is not null;
            case GenericMVar gmv:
                if (methodArgs is null || gmv.Number >= methodArgs.Count)
                {
                    result = null;
                    return false;
                }
                result = methodArgs[(int)gmv.Number]?.RemovePinnedAndModifiers();
                return result is not null;
            case SZArraySig sz:
                if (!TrySubstituteTypeSig(sz.Next, typeArgs, methodArgs, out var szNext) || szNext is null)
                {
                    result = null;
                    return false;
                }
                result = ReferenceEquals(szNext, sz.Next) ? result : new SZArraySig(szNext);
                return true;
            case ArraySig arr:
                if (!TrySubstituteTypeSig(arr.Next, typeArgs, methodArgs, out var arrNext) || arrNext is null)
                {
                    result = null;
                    return false;
                }
                result = ReferenceEquals(arrNext, arr.Next)
                    ? result
                    : new ArraySig(arrNext, arr.Rank, arr.Sizes, arr.LowerBounds);
                return true;
            case GenericInstSig gi:
                var changed = false;
                var newArgs = new List<TypeSig>(gi.GenericArguments.Count);
                foreach (var arg in gi.GenericArguments)
                {
                    if (!TrySubstituteTypeSig(arg, typeArgs, methodArgs, out var subArg) || subArg is null)
                    {
                        result = null;
                        return false;
                    }
                    if (!ReferenceEquals(subArg, arg))
                        changed = true;
                    newArgs.Add(subArg);
                }
                result = changed ? new GenericInstSig(gi.GenericType, newArgs) : result;
                return true;
            case ByRefSig byRef:
                if (!TrySubstituteTypeSig(byRef.Next, typeArgs, methodArgs, out var brNext) || brNext is null)
                {
                    result = null;
                    return false;
                }
                result = ReferenceEquals(brNext, byRef.Next) ? result : new ByRefSig(brNext);
                return true;
            case PtrSig:
                result = null;
                return false;
            default:
                return true;
        }
    }

    public static bool CanStaticDispatchType(ITypeDefOrRef type, VmOp opcode, ModuleDef dest)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(dest);

        if (HasOpenGenericParameter(type) || !IsAccessibleType(type, dest))
            return false;

        if (type is TypeSpec { TypeSig: ByRefSig or PtrSig })
            return false;

        if (opcode == VmOp.Newarr)
            return !string.Equals(type.FullName, "System.Void", StringComparison.Ordinal);

        if (opcode is VmOp.Box or VmOp.UnboxAny or VmOp.Initobj or VmOp.Ldobj or VmOp.Stobj)
            return TryClassifyTypeDefOrRef(type, dest, out var k, out _, out _) && (k & VmKindByRefFlag) == 0 && k != VmKindVoid;

        return true;
    }

    internal static bool HasOpenGenericMember(IMemberRef? member)
    {
        switch (member)
        {
            case null:
                return false;
            case MethodSpec spec:
                if (spec.Method is null || spec.GenericInstMethodSig is null)
                    return true;
                if (spec.Method.MethodSig is not { } baseSig ||
                    baseSig.GenParamCount != spec.GenericInstMethodSig.GenericArguments.Count)
                {
                    return true;
                }
                if (HasOpenGenericParameter(spec.Method.DeclaringType))
                    return true;
                foreach (var arg in spec.GenericInstMethodSig.GenericArguments)
                {
                    if (HasOpenGenericSig(arg))
                        return true;
                }
                return false;
            case IMethod method:
                if (method.MethodSig is { GenParamCount: > 0 })
                    return true;
                return HasOpenGenericParameter(method.DeclaringType);
            default:
                return HasOpenGenericParameter(member.DeclaringType);
        }
    }

    internal static bool HasOpenGenericParameter(ITypeDefOrRef? type) =>
        type switch
        {
            null => false,
            TypeSpec spec => HasOpenGenericSig(spec.TypeSig),
            TypeDef td => HasGenericDeclaringType(td),
            TypeRef tr => TypeRefHasGenericParameters(tr),
            _ => false
        };

    private static bool HasGenericDeclaringType(TypeDef? type)
    {
        for (var cur = type; cur is not null; cur = cur.DeclaringType)
        {
            if (cur.HasGenericParameters)
                return true;
        }

        return false;
    }

    private static bool TypeRefHasGenericParameters(TypeRef tr)
    {
        for (TypeRef? cur = tr; cur is not null; cur = cur.ResolutionScope as TypeRef)
        {
            if (cur.ResolveTypeDef() is { } td)
                return HasGenericDeclaringType(td);
            if (HasGenericAritySuffix(cur.Name))
                return true;
        }

        return false;
    }

    private static bool HasGenericAritySuffix(UTF8String? name)
    {
        var s = UTF8String.ToSystemStringOrEmpty(name);
        var tick = s.LastIndexOf('`');
        if (tick < 0 || tick == s.Length - 1)
            return false;
        for (var i = tick + 1; i < s.Length; i++)
        {
            if (s[i] is < '0' or > '9')
                return false;
        }

        return true;
    }

    internal static bool HasOpenGenericSig(TypeSig? sig)
    {
        while (sig is not null)
        {
            sig = sig.RemovePinnedAndModifiers();
            if (sig is GenericSig)
                return true;
            if (sig is GenericInstSig gi)
            {
                if (gi.GenericArguments.Count == 0)
                    return true;
                foreach (var arg in gi.GenericArguments)
                {
                    if (HasOpenGenericSig(arg))
                        return true;
                }
                return false;
            }
            if (sig is TypeDefOrRefSig tdr)
                return HasOpenGenericParameter(tdr.TypeDefOrRef);
            if (sig is NonLeafSig nonLeaf)
            {
                sig = nonLeaf.Next;
                continue;
            }

            return false;
        }

        return false;
    }

    public static bool IsAccessibleType(ITypeDefOrRef? type, ModuleDef dest)
    {
        if (type is null)
            return false;
        if (type is TypeSpec spec)
            return IsAccessibleTypeSig(spec.TypeSig, dest);
        if (type is TypeDef td)
            return IsAccessibleTypeDef(td, dest);
        if (type is TypeRef tr)
        {
            var resolved = tr.ResolveTypeDef();
            if (resolved is not null)
                return IsAccessibleTypeDef(resolved, dest);
            if (IsKnownFrameworkNonRefStruct(tr))
                return true;
            return tr.ResolutionScope is not TypeRef;
        }

        return false;
    }

    public static bool IsAccessibleTypeSig(TypeSig? sig, ModuleDef dest)
    {
        sig = sig?.RemovePinnedAndModifiers();
        while (sig is NonLeafSig nonLeaf)
        {
            if (sig is GenericInstSig)
                break;
            sig = nonLeaf.Next?.RemovePinnedAndModifiers();
        }

        if (sig is null)
            return false;

        if (sig is GenericInstSig generic)
        {
            if (generic.GenericType?.TypeDefOrRef is not { } genericDef)
                return false;
            if (genericDef is TypeDef td)
            {
                if (!IsAccessibleTypeDef(td, dest))
                    return false;
            }
            else if (genericDef is TypeRef tr)
            {
                var resolved = tr.ResolveTypeDef();
                if (resolved is not null)
                {
                    if (!IsAccessibleTypeDef(resolved, dest))
                        return false;
                }
                else if (!IsKnownFrameworkNonRefStruct(tr) && tr.ResolutionScope is TypeRef)
                {
                    return false;
                }
            }
            else if (!IsAccessibleType(genericDef, dest))
            {
                return false;
            }

            foreach (var arg in generic.GenericArguments)
            {
                if (!IsAccessibleTypeSig(arg, dest))
                    return false;
            }
            return true;
        }

        if (sig is TypeDefOrRefSig tdr)
            return IsAccessibleType(tdr.TypeDefOrRef, dest);

        return sig is CorLibTypeSig;
    }

    public static bool TryClassifyTypeDefOrRef(
        ITypeDefOrRef type,
        ModuleDef dest,
        out byte kind,
        out bool isValueType,
        out ElementType? enumUnderlying)
    {
        kind = VmKindRef;
        isValueType = false;
        enumUnderlying = null;

        if (type is TypeSpec spec)
            return TryClassifyTypeSig(spec.TypeSig, dest, out kind, out isValueType, out enumUnderlying);

        if (type is TypeDef td)
            return TryClassifyTypeDef(td, out kind, out isValueType, out enumUnderlying);

        if (TryClassifyKnownCorlibFullName(type.FullName, out kind, out isValueType))
            return true;

        if (string.Equals(type.FullName, NullableFullName, StringComparison.Ordinal))
            return false;

        if (IsKnownFrameworkNonRefStruct(type))
        {
            kind = VmKindStruct;
            isValueType = true;
            return true;
        }

        var resolved = type.ResolveTypeDef();
        if (resolved is not null)
            return TryClassifyTypeDef(resolved, out kind, out isValueType, out enumUnderlying);

        return false;
    }

    public static bool TryClassifyTypeSig(
        TypeSig? sig,
        ModuleDef dest,
        out byte kind,
        out bool isValueType,
        out ElementType? enumUnderlying)
    {
        kind = VmKindRef;
        isValueType = false;
        enumUnderlying = null;

        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
            return false;

        switch (sig.ElementType)
        {
            case ElementType.Void:
                kind = VmKindVoid;
                return true;
            case ElementType.Boolean:
                kind = VmKindBool;
                isValueType = true;
                return true;
            case ElementType.Char:
                kind = VmKindChar;
                isValueType = true;
                return true;
            case ElementType.I1:
                kind = VmKindI1;
                isValueType = true;
                return true;
            case ElementType.U1:
                kind = VmKindU1;
                isValueType = true;
                return true;
            case ElementType.I2:
                kind = VmKindI2;
                isValueType = true;
                return true;
            case ElementType.U2:
                kind = VmKindU2;
                isValueType = true;
                return true;
            case ElementType.I4:
                kind = VmKindI4;
                isValueType = true;
                return true;
            case ElementType.U4:
                kind = VmKindU4;
                isValueType = true;
                return true;
            case ElementType.I8:
                kind = VmKindI8;
                isValueType = true;
                return true;
            case ElementType.U8:
                kind = VmKindU8;
                isValueType = true;
                return true;
            case ElementType.R4:
                kind = VmKindR4;
                isValueType = true;
                return true;
            case ElementType.R8:
                kind = VmKindR8;
                isValueType = true;
                return true;
            case ElementType.I:
            case ElementType.U:
                kind = VmKindNativeInt;
                isValueType = true;
                return true;
            case ElementType.Class:
            case ElementType.String:
            case ElementType.Object:
            case ElementType.SZArray:
            case ElementType.Array:
                kind = VmKindRef;
                isValueType = false;
                return true;
            case ElementType.Var:
            case ElementType.MVar:
                return false;
            case ElementType.ByRef:
            {
                var byRef = (ByRefSig)sig;
                var next = byRef.Next?.RemovePinnedAndModifiers();
                if (next is null || next.ElementType == ElementType.ByRef || next.ElementType == ElementType.Void)
                    return false;
                if (!TryClassifyTypeSig(next, dest, out var elemKind, out _, out enumUnderlying))
                    return false;
                if (elemKind == VmKindUnknown || (elemKind & VmKindByRefFlag) != 0)
                    return false;
                kind = (byte)(VmKindByRefFlag | elemKind);
                isValueType = false;
                return true;
            }
            case ElementType.GenericInst:
            {
                var generic = (GenericInstSig)sig;
                if (HasOpenGenericSig(generic))
                    return false;

                var rawType = generic.GenericType?.TypeDefOrRef;
                if (rawType is null)
                    return false;

                if (string.Equals(rawType.FullName, NullableFullName, StringComparison.Ordinal))
                {
                    if (generic.GenericArguments.Count != 1)
                        return false;
                    if (!TryClassifyTypeSig(generic.GenericArguments[0], dest, out var innerKind, out var innerIsVt, out _) ||
                        !innerIsVt || (innerKind & VmKindByRefFlag) != 0)
                    {
                        return false;
                    }
                    kind = VmKindStruct;
                    isValueType = true;
                    return true;
                }

                if (!generic.GenericType!.IsValueType)
                {
                    kind = VmKindRef;
                    isValueType = false;
                    return true;
                }

                var resolved = rawType.ResolveTypeDef();
                if (resolved is not null)
                    return TryClassifyTypeDef(resolved, out kind, out isValueType, out enumUnderlying);

                if (IsKnownFrameworkNonRefStruct(rawType))
                {
                    isValueType = true;
                    kind = VmKindStruct;
                    return true;
                }

                return false;
            }
            case ElementType.ValueType:
            {
                isValueType = true;
                if (sig is not TypeDefOrRefSig tdr || tdr.TypeDefOrRef is null)
                    return false;

                if (TryClassifyKnownCorlibFullName(tdr.TypeDefOrRef.FullName, out kind, out isValueType))
                    return true;

                if (IsKnownFrameworkNonRefStruct(tdr.TypeDefOrRef))
                {
                    kind = VmKindStruct;
                    isValueType = true;
                    return true;
                }

                var resolved = tdr.TypeDefOrRef.ResolveTypeDef();
                if (resolved is null)
                    return false;

                return TryClassifyTypeDef(resolved, out kind, out isValueType, out enumUnderlying);
            }
            default:
                return false;
        }
    }

    private static bool TryClassifyTypeDef(
        TypeDef td,
        out byte kind,
        out bool isValueType,
        out ElementType? enumUnderlying)
    {
        kind = VmKindRef;
        enumUnderlying = null;

        if (HasIsByRefLikeAttribute(td) ||
            string.Equals(td.FullName, NullableFullName, StringComparison.Ordinal))
        {
            isValueType = td.IsValueType;
            return false;
        }

        if (TryClassifyKnownCorlibFullName(td.FullName, out kind, out isValueType))
            return true;

        if (td.IsEnum)
        {
            isValueType = true;
            var underlying = td.GetEnumUnderlyingType()?.RemovePinnedAndModifiers();
            if (underlying is null || !TryMapPrimitiveElementType(underlying.ElementType, out kind))
                return false;
            enumUnderlying = underlying.ElementType;
            return true;
        }

        if (td.IsValueType)
        {
            isValueType = true;
            kind = VmKindStruct;
            return true;
        }

        isValueType = false;
        kind = VmKindRef;
        return true;
    }

    private static bool IsProvablyReferenceClass(ITypeDefOrRef type)
    {
        if (type.ResolveTypeDef() is { } resolved)
            return !resolved.IsValueType && !HasIsByRefLikeAttribute(resolved);

        return IsKnownFrameworkReferenceClass(type);
    }

    internal static bool IsKnownFrameworkNonRefStruct(ITypeDefOrRef? type) =>
        type is TypeRef tr &&
        KnownFrameworkNonRefStructNames.Contains(tr.FullName) &&
        IsFrameworkAssemblyScope(tr);

    private static bool IsKnownFrameworkReferenceClass(ITypeDefOrRef? type) =>
        type is TypeRef tr &&
        KnownFrameworkReferenceClassNames.Contains(tr.FullName) &&
        IsFrameworkAssemblyScope(tr);

    private static bool IsFrameworkAssemblyScope(TypeRef tr)
    {
        var root = tr;
        while (root.ResolutionScope is TypeRef parent)
            root = parent;
        if (root.ResolutionScope is not AssemblyRef asm)
            return false;
        return UTF8String.ToSystemStringOrEmpty(asm.Name) is
            "mscorlib" or "System.Runtime" or "System.Private.CoreLib" or "netstandard" or
            "System.Collections" or "System.ValueTuple" or "System.Threading" or "System.Runtime.Extensions";
    }

    private static bool HasIsByRefLikeAttribute(TypeDef type)
    {
        foreach (var attr in type.CustomAttributes)
        {
            if (attr.TypeFullName == IsByRefLikeAttribute)
                return true;
        }

        return false;
    }

    private static bool TryMapPrimitiveElementType(ElementType elementType, out byte kind)
    {
        switch (elementType)
        {
            case ElementType.Boolean:
                kind = VmKindBool;
                return true;
            case ElementType.Char:
                kind = VmKindChar;
                return true;
            case ElementType.I1:
                kind = VmKindI1;
                return true;
            case ElementType.U1:
                kind = VmKindU1;
                return true;
            case ElementType.I2:
                kind = VmKindI2;
                return true;
            case ElementType.U2:
                kind = VmKindU2;
                return true;
            case ElementType.I4:
                kind = VmKindI4;
                return true;
            case ElementType.U4:
                kind = VmKindU4;
                return true;
            case ElementType.I8:
                kind = VmKindI8;
                return true;
            case ElementType.U8:
                kind = VmKindU8;
                return true;
            default:
                kind = VmKindRef;
                return false;
        }
    }

    private static bool TryClassifyKnownCorlibFullName(string fullName, out byte kind, out bool isValueType)
    {
        switch (fullName)
        {
            case "System.Void":
                kind = VmKindVoid;
                isValueType = false;
                return true;
            case "System.Boolean":
                kind = VmKindBool;
                isValueType = true;
                return true;
            case "System.Char":
                kind = VmKindChar;
                isValueType = true;
                return true;
            case "System.SByte":
                kind = VmKindI1;
                isValueType = true;
                return true;
            case "System.Byte":
                kind = VmKindU1;
                isValueType = true;
                return true;
            case "System.Int16":
                kind = VmKindI2;
                isValueType = true;
                return true;
            case "System.UInt16":
                kind = VmKindU2;
                isValueType = true;
                return true;
            case "System.Int32":
                kind = VmKindI4;
                isValueType = true;
                return true;
            case "System.UInt32":
                kind = VmKindU4;
                isValueType = true;
                return true;
            case "System.Int64":
                kind = VmKindI8;
                isValueType = true;
                return true;
            case "System.UInt64":
                kind = VmKindU8;
                isValueType = true;
                return true;
            case "System.Single":
                kind = VmKindR4;
                isValueType = true;
                return true;
            case "System.Double":
                kind = VmKindR8;
                isValueType = true;
                return true;
            case "System.IntPtr":
            case "System.UIntPtr":
                kind = VmKindNativeInt;
                isValueType = true;
                return true;
            case "System.String":
            case "System.Object":
            case "System.ValueType":
            case "System.Enum":
                kind = VmKindRef;
                isValueType = false;
                return true;
            default:
                kind = VmKindRef;
                isValueType = false;
                return false;
        }
    }

    private static bool IsSameAssembly(ModuleDef? memberModule, IAssembly? memberAsm, ModuleDef dest)
    {
        if (memberModule == dest)
            return true;
        return memberAsm is not null &&
               dest.Assembly is not null &&
               string.Equals(memberAsm.FullName, dest.Assembly.FullName, StringComparison.Ordinal);
    }

    private static bool IsAccessibleTypeDef(TypeDef td, ModuleDef dest)
    {
        var sameAssembly = IsSameAssembly(td.Module, td.DefinitionAssembly, dest);
        for (var cur = td; cur is not null; cur = cur.DeclaringType)
        {
            if (cur.DeclaringType is null)
                return sameAssembly ? cur.IsPublic || cur.IsNotPublic : cur.IsPublic;

            if (sameAssembly)
            {
                if (!(cur.IsNestedPublic || cur.IsNestedAssembly || cur.IsNestedFamilyOrAssembly))
                    return false;
            }
            else if (!cur.IsNestedPublic)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsAccessibleMethodDef(MethodDef method, ModuleDef dest)
    {
        var sameAssembly = IsSameAssembly(method.Module, method.DeclaringType?.DefinitionAssembly, dest);
        if (sameAssembly)
            return method.IsPublic || method.IsAssembly || method.IsFamilyOrAssembly;
        return method.IsPublic;
    }

    private static bool IsAccessibleFieldDef(FieldDef field, ModuleDef dest)
    {
        var sameAssembly = IsSameAssembly(field.Module, field.DeclaringType?.DefinitionAssembly, dest);
        if (sameAssembly)
            return field.IsPublic || field.IsAssembly || field.IsFamilyOrAssembly;
        return field.IsPublic;
    }
}
