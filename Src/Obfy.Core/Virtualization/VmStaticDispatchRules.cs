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
    public const byte VmKindUnknown = 0xFF;

    public const byte VmTypeI4 = 0;
    public const byte VmTypeI8 = 1;
    public const byte VmTypeR4 = 2;
    public const byte VmTypeR8 = 3;
    public const byte VmTypeO = 4;

    public static bool CanStaticDispatchMethod(IMethod method, bool isNewobj, ModuleDef dest)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(dest);

        if (method is MethodSpec || method.MethodSig is not { } sig)
            return false;
        if (sig.GenParamCount > 0 || sig.ExplicitThis)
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
            return false;
        }

        if (!IsAccessibleType(method.DeclaringType, dest))
            return false;

        if (isNewobj && TryClassifyTypeDefOrRef(method.DeclaringType!, dest, out _, out var declIsValueType, out _) && declIsValueType)
            return false;

        var resolved = method as MethodDef ?? method.ResolveMethodDef();
        if (resolved is not null)
        {
            if (!IsAccessibleMethodDef(resolved, dest))
                return false;
        }
        else if (method.DeclaringType is TypeDef)
        {
            return false;
        }

        if (!isNewobj)
        {
            var retSig = ResolveMemberTypeSig(sig.RetType, method.DeclaringType);
            if (!IsAccessibleTypeSig(retSig, dest))
                return false;
            if (!TryClassifyTypeSig(retSig, dest, out _, out _, out _))
                return false;
        }

        foreach (var param in sig.Params)
        {
            var paramSig = ResolveMemberTypeSig(param, method.DeclaringType);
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

        if (field.FieldSig?.Type is not { } fieldType)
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
        return IsAccessibleTypeSig(resolvedFieldType, dest) &&
               TryClassifyTypeSig(resolvedFieldType, dest, out _, out _, out _);
    }

    public static TypeSig? ResolveMemberTypeSig(TypeSig? sig, ITypeDefOrRef? declaringType)
    {
        if (sig is null)
            return null;

        var typeArgs = (declaringType as TypeSpec)?.TypeSig?.RemovePinnedAndModifiers() is GenericInstSig gen
            ? gen.GenericArguments
            : null;
        return TrySubstituteTypeSig(sig, typeArgs, out var resolved) ? resolved : null;
    }

    private static bool TrySubstituteTypeSig(TypeSig? sig, IList<TypeSig>? typeArgs, out TypeSig? result)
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
            case GenericMVar:
                result = null;
                return false;
            case SZArraySig sz:
                if (!TrySubstituteTypeSig(sz.Next, typeArgs, out var szNext) || szNext is null)
                {
                    result = null;
                    return false;
                }
                result = ReferenceEquals(szNext, sz.Next) ? result : new SZArraySig(szNext);
                return true;
            case ArraySig arr:
                if (!TrySubstituteTypeSig(arr.Next, typeArgs, out var arrNext) || arrNext is null)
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
                    if (!TrySubstituteTypeSig(arg, typeArgs, out var subArg) || subArg is null)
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
            case ByRefSig or PtrSig:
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

        if (!IsAccessibleType(type, dest))
            return false;

        if (opcode == VmOp.Newarr)
            return !string.Equals(type.FullName, "System.Void", StringComparison.Ordinal);

        if (opcode is VmOp.Box or VmOp.UnboxAny)
            return TryClassifyTypeDefOrRef(type, dest, out _, out _, out _);

        return true;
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
            if (!IsAccessibleType(generic.GenericType?.TypeDefOrRef, dest))
                return false;
            foreach (var arg in generic.GenericArguments)
            {
                if (!IsAccessibleTypeSig(arg, dest))
                    return false;
            }
            return true;
        }

        if (sig is TypeDefOrRefSig tdr)
            return IsAccessibleType(tdr.TypeDefOrRef, dest);

        return sig is CorLibTypeSig or GenericSig;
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
            case ElementType.GenericInst:
            {
                var generic = (GenericInstSig)sig;
                if (!generic.GenericType.IsValueType)
                {
                    kind = VmKindRef;
                    isValueType = false;
                    return true;
                }

                isValueType = true;
                kind = VmKindRef;
                return true;
            }
            case ElementType.ValueType:
            {
                isValueType = true;
                if (sig is not TypeDefOrRefSig tdr || tdr.TypeDefOrRef is null)
                    return false;

                if (TryClassifyKnownCorlibFullName(tdr.TypeDefOrRef.FullName, out kind, out isValueType))
                    return true;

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
            kind = VmKindRef;
            return true;
        }

        isValueType = false;
        kind = VmKindRef;
        return true;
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
