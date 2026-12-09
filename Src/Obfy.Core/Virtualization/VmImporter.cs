using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Virtualization;

/// <summary>
/// Copies <c>Obfy.Runtime.Vm</c> from the embedded runtime into a target module and emits its
/// table-initializing <c>.cctor</c>.
/// </summary>
public static class VmImporter
{
    public const string EmbeddedName = "Obfy.VmRuntime.dll";

    private const string VmFullName = "Obfy.Runtime.Vm";
    private const int StelemIntThreshold = 16;

    public static TypeDef Import(
        PipelineContext context,
        byte[] code,
        int[] starts,
        byte[] opMap,
        byte[] xorKey,
        IReadOnlyList<IMethod> methods,
        IReadOnlyList<IField> fields,
        IReadOnlyList<ITypeDefOrRef> types,
        IReadOnlyList<ITypeDefOrRef> returnTypes,
        IReadOnlyList<ITypeDefOrRef>? argumentTypes = null,
        IReadOnlyList<int>? argumentCounts = null,
        byte[]? localCounts = null,
        byte[]? maxStacks = null,
        byte opMapMask = 0,
        byte xorKeyMask = 0,
        int idMask = 0)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(starts);
        ArgumentNullException.ThrowIfNull(opMap);
        ArgumentNullException.ThrowIfNull(xorKey);
        ArgumentNullException.ThrowIfNull(methods);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(returnTypes);
        argumentCounts ??= new int[starts.Length];
        argumentTypes ??= Array.Empty<ITypeDefOrRef>();
        if (argumentCounts.Count != starts.Length)
            throw new ArgumentException("argumentCounts length must match starts.", nameof(argumentCounts));
        var declared = 0;
        foreach (var count in argumentCounts)
        {
            if (count < 0)
                throw new ArgumentException("argumentCounts cannot be negative.", nameof(argumentCounts));
            declared += count;
        }

        if (argumentTypes.Count != declared)
            throw new ArgumentException("argumentTypes length must equal the sum of argumentCounts.", nameof(argumentTypes));

        if (localCounts is null)
        {
            localCounts = new byte[starts.Length];
            Array.Fill(localCounts, (byte)255);
        }
        else if (localCounts.Length != starts.Length)
        {
            throw new ArgumentException("localCounts length must match starts.", nameof(localCounts));
        }

        if (maxStacks is null)
        {
            maxStacks = new byte[starts.Length];
            Array.Fill(maxStacks, (byte)VmIsa.MaxEvalStack);
        }
        else if (maxStacks.Length != starts.Length)
        {
            throw new ArgumentException("maxStacks length must match starts.", nameof(maxStacks));
        }

        var dest = context.RequireModule();
        var vmType = CopyVmType(dest);
        RetargetCorlib(vmType, dest);
        ReplaceCctor(
            vmType, dest, code, starts, opMap, xorKey, methods, fields, types, returnTypes,
            argumentTypes, argumentCounts, localCounts, maxStacks, opMapMask, xorKeyMask, idMask);
        RuntimeInjection.Register(context, vmType, RuntimeHelperOptions.Interpreter);
        return vmType;
    }

    public static void WriteStub(MethodDef method, MethodDef run, int id, int idMask = 0)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(run);
        var module = method.Module
            ?? throw new InvalidOperationException("Virtualization failed: stub method has no module.");
        var argc = method.Parameters.Count;
        var body = new CilBody { MaxStack = 8 };
        body.Instructions.Add(Instruction.CreateLdcI4(id ^ idMask));
        body.Instructions.Add(Instruction.CreateLdcI4(argc));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Object.ToTypeDefOrRef()));
        for (var i = 0; i < argc; i++)
        {
            var param = method.Parameters[i];
            body.Instructions.Add(Instruction.Create(OpCodes.Dup));
            body.Instructions.Add(Instruction.CreateLdcI4(i));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, param));
            var paramType = param.Type.RemovePinnedAndModifiers();
            if (paramType is not null && paramType.IsValueType)
                body.Instructions.Add(Instruction.Create(OpCodes.Box, paramType.ToTypeDefOrRef()));
            body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Call, run));
        var ret = method.MethodSig?.RetType.RemovePinnedAndModifiers();
        if (ret is null || ret.ElementType == ElementType.Void)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Pop));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }
        else if (ret.IsValueType)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, ret.ToTypeDefOrRef()));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }
        else
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Castclass, ret.ToTypeDefOrRef()));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }

        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static TypeDef CopyVmType(ModuleDef dest)
    {
        using var source = ModuleDefMD.Load(ReadEmbeddedBytes());
        var origin = source.Find(VmFullName, isReflectionName: false)
            ?? throw new InvalidOperationException(
                $"Virtualization failed: embedded {EmbeddedName} does not contain {VmFullName}.");

        var map = new Dictionary<IDnlibDef, IDnlibDef>();
        var cloned = CloneTypeSkeleton(origin, map);
        EnsureUniqueName(dest, cloned);
        dest.Types.Add(cloned);

        var importer = new Importer(
            dest,
            ImporterOptions.TryToUseDefs,
            new GenericParamContext(),
            new CopiedMemberMapper(dest, map));

        CopyTypeContents(origin, cloned, importer, map);
        return cloned;
    }

    /// <summary>
    /// Output that already carries an unrenamed VM would otherwise get a second TypeDef with the
    /// identical full name, which ECMA-335 forbids. The copy moves to a free sub-namespace instead:
    /// the type keeps its <c>Vm</c> name and stays inside <c>Obfy.Runtime.*</c>, which is how the
    /// other passes recognize (and leave alone) the interpreter.
    /// </summary>
    private static void EnsureUniqueName(ModuleDef dest, TypeDef cloned)
    {
        var taken = new HashSet<string>(dest.Types.Select(t => t.FullName), StringComparer.Ordinal);
        if (!taken.Contains(cloned.FullName))
            return;

        var ns = UTF8String.ToSystemStringOrEmpty(cloned.Namespace);
        var name = UTF8String.ToSystemStringOrEmpty(cloned.Name);
        for (var n = 2; ; n++)
        {
            var candidate = ns + ".Copy" + n;
            if (taken.Contains(candidate + "." + name))
                continue;
            cloned.Namespace = candidate;
            return;
        }
    }

    private static TypeDefUser CloneTypeSkeleton(TypeDef origin, Dictionary<IDnlibDef, IDnlibDef> map)
    {
        var attributes = origin.DeclaringType is null
            ? (origin.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.NotPublic
            : origin.Attributes;
        var cloned = new TypeDefUser(origin.Namespace, origin.Name)
        {
            Attributes = attributes
        };
        if (origin.ClassLayout is not null)
            cloned.ClassLayout = new ClassLayoutUser(origin.ClassLayout.PackingSize, origin.ClassLayout.ClassSize);

        foreach (var gp in origin.GenericParameters)
            cloned.GenericParameters.Add(new GenericParamUser(gp.Number, gp.Flags, gp.Name));

        map[origin] = cloned;
        foreach (var nested in origin.NestedTypes)
            cloned.NestedTypes.Add(CloneTypeSkeleton(nested, map));
        return cloned;
    }

    /// <summary>
    /// Copies the type and its nested types in two steps: every field and method of the whole family is
    /// declared (and entered in <paramref name="map"/>) first, and only then are the bodies copied. A body
    /// of the outer type reads and writes the fields of its nested structs, and a field or method that was
    /// not mapped yet is imported as a <see cref="MemberRef"/> on a type of this module. The CLR binds such
    /// a reference by name when the method is compiled, so renaming the member afterwards (the interpreter
    /// is renamed like any other type) leaves it dangling: <c>MissingFieldException: Field not found</c>.
    /// With the map complete, every reference inside the interpreter is the copied definition itself and
    /// follows a rename.
    /// </summary>
    private static void CopyTypeContents(
        TypeDef origin,
        TypeDef cloned,
        Importer importer,
        Dictionary<IDnlibDef, IDnlibDef> map)
    {
        var methodsToCopy = new List<(MethodDef Origin, MethodDef Cloned)>();
        DeclareTypeMembers(origin, cloned, importer, map, methodsToCopy);

        foreach (var (originMethod, clonedMethod) in methodsToCopy)
            CopyMethodBody(originMethod, clonedMethod, importer, map);
    }

    private static void DeclareTypeMembers(
        TypeDef origin,
        TypeDef cloned,
        Importer importer,
        Dictionary<IDnlibDef, IDnlibDef> map,
        List<(MethodDef Origin, MethodDef Cloned)> methodsToCopy)
    {
        cloned.BaseType = origin.BaseType is null ? null : importer.Import(origin.BaseType);
        foreach (var iface in origin.Interfaces)
            cloned.Interfaces.Add(new InterfaceImplUser(importer.Import(iface.Interface)));

        foreach (var field in origin.Fields)
        {
            var clonedField = new FieldDefUser(
                field.Name,
                importer.Import(field.FieldSig),
                field.Attributes)
            {
                InitialValue = field.InitialValue is null ? null : (byte[])field.InitialValue.Clone()
            };
            map[field] = clonedField;
            cloned.Fields.Add(clonedField);
        }

        foreach (var method in origin.Methods)
        {
            if (method.IsStaticConstructor)
                continue;

            var methodAttributes = origin.DeclaringType is null && method.IsPublic
                ? (method.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Assembly
                : method.Attributes;
            var clonedMethod = new MethodDefUser(
                method.Name,
                importer.Import(method.MethodSig),
                method.ImplAttributes,
                methodAttributes);
            foreach (var param in method.ParamDefs)
                clonedMethod.ParamDefs.Add(new ParamDefUser(param.Name, param.Sequence, param.Attributes));
            map[method] = clonedMethod;
            cloned.Methods.Add(clonedMethod);
            methodsToCopy.Add((method, clonedMethod));
        }

        foreach (var nested in origin.NestedTypes)
            DeclareTypeMembers(nested, (TypeDef)map[nested], importer, map, methodsToCopy);
    }

    private static void CopyMethodBody(
        MethodDef origin,
        MethodDef cloned,
        Importer importer,
        Dictionary<IDnlibDef, IDnlibDef> map)
    {
        if (origin.Body is null)
            throw new InvalidOperationException(
                $"Virtualization failed: embedded method '{origin.FullName}' has no body.");

        var body = origin.Body;
        var newBody = new CilBody
        {
            InitLocals = body.InitLocals,
            MaxStack = body.MaxStack
        };
        cloned.Body = newBody;

        var localMap = new Dictionary<Local, Local>();
        foreach (var local in body.Variables)
        {
            var clonedLocal = new Local(importer.Import(local.Type), local.Name);
            localMap[local] = clonedLocal;
            newBody.Variables.Add(clonedLocal);
        }

        var instrMap = new Dictionary<Instruction, Instruction>();
        foreach (var instr in body.Instructions)
        {
            var clonedInstr = new Instruction(instr.OpCode, instr.Operand);
            instrMap[instr] = clonedInstr;
            newBody.Instructions.Add(clonedInstr);
        }

        foreach (var clonedInstr in newBody.Instructions)
            clonedInstr.Operand = RemapOperand(clonedInstr.Operand, cloned, importer, map, localMap, instrMap);

        foreach (var eh in body.ExceptionHandlers)
        {
            newBody.ExceptionHandlers.Add(new ExceptionHandler(eh.HandlerType)
            {
                CatchType = eh.CatchType is null ? null : importer.Import(eh.CatchType),
                TryStart = MapInstruction(eh.TryStart, instrMap),
                TryEnd = MapInstruction(eh.TryEnd, instrMap),
                HandlerStart = MapInstruction(eh.HandlerStart, instrMap),
                HandlerEnd = MapInstruction(eh.HandlerEnd, instrMap),
                FilterStart = MapInstruction(eh.FilterStart, instrMap)
            });
        }

        newBody.UpdateInstructionOffsets();
    }

    private static Instruction? MapInstruction(Instruction? instr, Dictionary<Instruction, Instruction> instrMap) =>
        instr is null ? null : instrMap[instr];

    private static object? RemapOperand(
        object? operand,
        MethodDef clonedMethod,
        Importer importer,
        Dictionary<IDnlibDef, IDnlibDef> map,
        Dictionary<Local, Local> localMap,
        Dictionary<Instruction, Instruction> instrMap)
    {
        switch (operand)
        {
            case null:
                return null;
            case Instruction target:
                return instrMap[target];
            case IList<Instruction> targets:
                return targets.Select(t => instrMap[t]).ToArray();
            case Local local:
                return localMap[local];
            case Parameter param:
                return clonedMethod.Parameters[param.Index];
            case TypeDef typeDef:
                return map.TryGetValue(typeDef, out var mappedType)
                    ? (TypeDef)mappedType
                    : importer.Import(typeDef);
            case FieldDef fieldDef:
                return map.TryGetValue(fieldDef, out var mappedField)
                    ? (FieldDef)mappedField
                    : importer.Import(fieldDef);
            case MethodDef methodDef:
                return map.TryGetValue(methodDef, out var mappedMethod)
                    ? (MethodDef)mappedMethod
                    : importer.Import(methodDef);
            case TypeSpec typeSpec:
                return importer.Import(typeSpec);
            case TypeRef typeRef:
                return importer.Import(typeRef);
            case MemberRef memberRef:
                return importer.Import(memberRef);
            case MethodSpec methodSpec:
                return importer.Import(methodSpec);
            case MethodSig methodSig:
                return importer.Import(methodSig);
            case ITypeDefOrRef type:
                return importer.Import(type);
            case IMethod method:
                return importer.Import(method);
            case IField field:
                return importer.Import(field);
            default:
                if (operand is IMemberRef or IType)
                    throw new InvalidOperationException(
                        $"Virtualization failed: unsupported operand type {operand.GetType().FullName} while copying VM IL.");
                return operand;
        }
    }

    private static void RetargetCorlib(TypeDef type, ModuleDef dest)
    {
        RetargetType(type.BaseType, dest);
        foreach (var iface in type.Interfaces)
            RetargetType(iface.Interface, dest);

        foreach (var field in type.Fields)
            RetargetSig(field.FieldType, dest);

        foreach (var method in type.Methods)
        {
            RetargetSig(method.MethodSig, dest);
            if (method.Body is null)
                continue;

            foreach (var local in method.Body.Variables)
                RetargetSig(local.Type, dest);

            foreach (var instr in method.Body.Instructions)
                RetargetOperand(instr.Operand, dest);

            foreach (var eh in method.Body.ExceptionHandlers)
                RetargetType(eh.CatchType, dest);
        }

        foreach (var nested in type.NestedTypes)
            RetargetCorlib(nested, dest);
    }

    private static void RetargetOperand(object? operand, ModuleDef dest)
    {
        switch (operand)
        {
            case TypeRef typeRef:
                RetargetTypeRef(typeRef, dest);
                break;
            case TypeSpec typeSpec:
                RetargetSig(typeSpec.TypeSig, dest);
                break;
            case MemberRef memberRef:
                RetargetType(memberRef.Class as ITypeDefOrRef, dest);
                RetargetSig(memberRef.MethodSig, dest);
                RetargetSig(memberRef.FieldSig, dest);
                break;
            case MethodSpec methodSpec:
                RetargetOperand(methodSpec.Method, dest);
                RetargetSig(methodSpec.GenericInstMethodSig, dest);
                break;
            case ITypeDefOrRef type:
                RetargetType(type, dest);
                break;
            case TypeSig sig:
                RetargetSig(sig, dest);
                break;
        }
    }

    private static void RetargetType(ITypeDefOrRef? type, ModuleDef dest)
    {
        switch (type)
        {
            case TypeRef typeRef:
                RetargetTypeRef(typeRef, dest);
                break;
            case TypeSpec typeSpec:
                RetargetSig(typeSpec.TypeSig, dest);
                break;
        }
    }

    private static void RetargetTypeRef(TypeRef typeRef, ModuleDef dest)
    {
        if (typeRef.ResolutionScope is TypeRef parent)
        {
            RetargetTypeRef(parent, dest);
            return;
        }

        if (typeRef.ResolutionScope is AssemblyRef assemblyRef && IsCorlibAssembly(assemblyRef.Name))
            typeRef.ResolutionScope = FrameworkReferences.Scope(dest, typeRef.Namespace, typeRef.Name);
    }

    private static void RetargetSig(CallingConventionSig? sig, ModuleDef dest)
    {
        switch (sig)
        {
            case MethodSig methodSig:
                RetargetSig(methodSig.RetType, dest);
                foreach (var param in methodSig.Params)
                    RetargetSig(param, dest);
                if (methodSig.ParamsAfterSentinel is null)
                    break;
                foreach (var param in methodSig.ParamsAfterSentinel)
                    RetargetSig(param, dest);
                break;
            case FieldSig fieldSig:
                RetargetSig(fieldSig.Type, dest);
                break;
            case GenericInstMethodSig generic:
                foreach (var arg in generic.GenericArguments)
                    RetargetSig(arg, dest);
                break;
        }
    }

    private static void RetargetSig(TypeSig? sig, ModuleDef dest)
    {
        while (sig is not null)
        {
            switch (sig)
            {
                case TypeDefOrRefSig tdr:
                    RetargetType(tdr.TypeDefOrRef, dest);
                    break;
                case GenericInstSig generic:
                    RetargetSig(generic.GenericType, dest);
                    foreach (var arg in generic.GenericArguments)
                        RetargetSig(arg, dest);
                    break;
                case ModifierSig modifier:
                    RetargetType(modifier.Modifier, dest);
                    break;
            }

            sig = sig.Next;
        }
    }

    private static void ReplaceCctor(
        TypeDef vmType,
        ModuleDef dest,
        byte[] code,
        int[] starts,
        byte[] opMap,
        byte[] xorKey,
        IReadOnlyList<IMethod> methods,
        IReadOnlyList<IField> fields,
        IReadOnlyList<ITypeDefOrRef> types,
        IReadOnlyList<ITypeDefOrRef> returnTypes,
        IReadOnlyList<ITypeDefOrRef> argumentTypes,
        IReadOnlyList<int> argumentCounts,
        byte[] localCounts,
        byte[] maxStacks,
        byte opMapMask,
        byte xorKeyMask,
        int idMask)
    {
        var existing = vmType.FindStaticConstructor();
        if (existing is not null)
            vmType.Methods.Remove(existing);

        var init = vmType.FindMethod("Init")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.Init was not found after import.");

        var initArray = new MemberRefUser(
            dest,
            "InitializeArray",
            MethodSig.CreateStatic(
                dest.CorLibTypes.Void,
                new ClassSig(CorlibRef(dest, "System", "Array")),
                new ValueTypeSig(CorlibRef(dest, "System", "RuntimeFieldHandle"))),
            CorlibRef(dest, "System.Runtime.CompilerServices", "RuntimeHelpers"));

        BuildResolvers(vmType, dest, methods, fields, types, returnTypes, argumentTypes);

        var maskedOpMap = new byte[opMap.Length];
        for (var i = 0; i < opMap.Length; i++)
            maskedOpMap[i] = (byte)(opMap[i] ^ (byte)(opMapMask ^ (i * 31)));

        var maskedXorKey = new byte[xorKey.Length];
        for (var i = 0; i < xorKey.Length; i++)
            maskedXorKey[i] = (byte)(xorKey[i] ^ (byte)(xorKeyMask ^ (i * 17)));

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(dest.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var body = new CilBody();
        cctor.Body = body;

        EmitByteArray(body, dest, vmType, code, initArray, "rva_code");
        EmitIntArray(body, dest, vmType, starts, initArray, "rva_starts");
        EmitByteArray(body, dest, vmType, maskedOpMap, initArray, "rva_opMap");
        EmitByteArray(body, dest, vmType, maskedXorKey, initArray, "rva_xorKey");
        body.Instructions.Add(Instruction.CreateLdcI4(methods.Count));
        body.Instructions.Add(Instruction.CreateLdcI4(fields.Count));
        body.Instructions.Add(Instruction.CreateLdcI4(types.Count));
        EmitIntArray(body, dest, vmType, argumentCounts as int[] ?? argumentCounts.ToArray(), initArray, "rva_argCounts");
        EmitByteArray(body, dest, vmType, localCounts, initArray, "rva_localCounts");
        EmitByteArray(body, dest, vmType, maxStacks, initArray, "rva_maxStacks");
        body.Instructions.Add(Instruction.CreateLdcI4(opMapMask));
        body.Instructions.Add(Instruction.CreateLdcI4(xorKeyMask));
        body.Instructions.Add(Instruction.CreateLdcI4(idMask));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, init));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        vmType.Methods.Add(cctor);
    }

    private static void EmitByteArray(
        CilBody body,
        ModuleDef dest,
        TypeDef vmType,
        byte[] data,
        MemberRef initArray,
        string rvaName)
    {
        body.Instructions.Add(Instruction.CreateLdcI4(data.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, dest.CorLibTypes.Byte.ToTypeDefOrRef()));
        if (data.Length == 0)
            return;

        body.Instructions.Add(Instruction.Create(OpCodes.Dup));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, CreateRvaField(vmType, dest, rvaName, data)));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, initArray));
    }

    private static void EmitIntArray(
        CilBody body,
        ModuleDef dest,
        TypeDef vmType,
        int[] data,
        MemberRef initArray,
        string rvaName)
    {
        body.Instructions.Add(Instruction.CreateLdcI4(data.Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, dest.CorLibTypes.Int32.ToTypeDefOrRef()));
        if (data.Length == 0)
            return;

        if (data.Length <= StelemIntThreshold)
        {
            for (var i = 0; i < data.Length; i++)
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Dup));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.CreateLdcI4(data[i]));
                body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
            }

            return;
        }

        var bytes = new byte[checked(data.Length * sizeof(int))];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        body.Instructions.Add(Instruction.Create(OpCodes.Dup));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, CreateRvaField(vmType, dest, rvaName, bytes)));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, initArray));
    }

    /// <summary>
    /// Gives every member the bytecode can name its own tiny helper (the ldtoken plus the
    /// Get*FromHandle call) and rebuilds the VM's resolvers as switches over those helpers. Nothing
    /// resolves until the VM first uses a member, and a member that cannot be resolved fails only
    /// the code using it: the CLR resolves an ldtoken when it compiles the method holding it.
    /// </summary>
    private static void BuildResolvers(
        TypeDef vmType,
        ModuleDef dest,
        IReadOnlyList<IMethod> methods,
        IReadOnlyList<IField> fields,
        IReadOnlyList<ITypeDefOrRef> types,
        IReadOnlyList<ITypeDefOrRef> returnTypes,
        IReadOnlyList<ITypeDefOrRef> argumentTypes)
    {
        var methodBase = CorlibRef(dest, "System.Reflection", "MethodBase");
        var fieldInfo = CorlibRef(dest, "System.Reflection", "FieldInfo");
        var typeType = CorlibRef(dest, "System", "Type");
        var runtimeTypeHandle = new ValueTypeSig(CorlibRef(dest, "System", "RuntimeTypeHandle"));
        var getMethodFromHandle = new MemberRefUser(
            dest,
            "GetMethodFromHandle",
            MethodSig.CreateStatic(
                new ClassSig(methodBase),
                new ValueTypeSig(CorlibRef(dest, "System", "RuntimeMethodHandle")),
                runtimeTypeHandle),
            methodBase);
        var getFieldFromHandle = new MemberRefUser(
            dest,
            "GetFieldFromHandle",
            MethodSig.CreateStatic(
                new ClassSig(fieldInfo),
                new ValueTypeSig(CorlibRef(dest, "System", "RuntimeFieldHandle")),
                runtimeTypeHandle),
            fieldInfo);
        var getTypeFromHandle = new MemberRefUser(
            dest,
            "GetTypeFromHandle",
            MethodSig.CreateStatic(
                new ClassSig(typeType),
                new ValueTypeSig(CorlibRef(dest, "System", "RuntimeTypeHandle"))),
            typeType);

        MethodDef TypeHelper(ITypeDefOrRef type, string name) => AddHelper(
            vmType, name, new ClassSig(typeType),
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, type));
                body.Instructions.Add(Instruction.Create(OpCodes.Call, getTypeFromHandle));
            });

        BuildResolver(vmType, "ResolveMethod", methods.Count, i => AddHelper(
            vmType, "<m" + i + ">", new ClassSig(methodBase),
            body =>
            {
                var method = methods[i];
                body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, method));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, DeclaringType(method)));
                body.Instructions.Add(Instruction.Create(OpCodes.Call, getMethodFromHandle));
            }));
        BuildResolver(vmType, "ResolveField", fields.Count, i => AddHelper(
            vmType, "<f" + i + ">", new ClassSig(fieldInfo),
            body =>
            {
                var field = fields[i];
                body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, field));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, DeclaringType(field)));
                body.Instructions.Add(Instruction.Create(OpCodes.Call, getFieldFromHandle));
            }));
        BuildResolver(vmType, "ResolveType", types.Count, i => TypeHelper(types[i], "<t" + i + ">"));

        // The signature types of the virtualized methods repeat heavily (System.Int32, System.Void...):
        // one helper per distinct type object.
        var shared = new Dictionary<ITypeDefOrRef, MethodDef>(ReferenceEqualityComparer.Instance);
        MethodDef Shared(ITypeDefOrRef type)
        {
            if (!shared.TryGetValue(type, out var helper))
                shared[type] = helper = TypeHelper(type, "<s" + shared.Count + ">");
            return helper;
        }

        BuildResolver(vmType, "ResolveReturnType", returnTypes.Count, i => Shared(returnTypes[i]));
        BuildResolver(vmType, "ResolveArgumentType", argumentTypes.Count, i => Shared(argumentTypes[i]));
    }

    private static MethodDef AddHelper(TypeDef vmType, string name, TypeSig returns, Action<CilBody> emit)
    {
        // NoInlining keeps the JIT from compiling the helper's tokens into the resolver that calls it.
        var helper = new MethodDefUser(
            name,
            MethodSig.CreateStatic(returns),
            MethodImplAttributes.IL | MethodImplAttributes.NoInlining,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);
        var body = new CilBody { MaxStack = 2 };
        emit(body);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        helper.Body = body;
        vmType.Methods.Add(helper);
        return helper;
    }

    private static void BuildResolver(TypeDef vmType, string name, int count, Func<int, MethodDef> helperFor)
    {
        if (count == 0)
            return;

        var resolver = vmType.FindMethod(name)
            ?? throw new InvalidOperationException(
                $"Virtualization failed: Obfy.Runtime.Vm.{name} was not found after import.");
        var cases = new Instruction[count];
        for (var i = 0; i < count; i++)
            cases[i] = Instruction.Create(OpCodes.Call, helperFor(i));

        var body = new CilBody { MaxStack = 2 };
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Switch, cases));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        foreach (var call in cases)
        {
            body.Instructions.Add(call);
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }

        body.UpdateInstructionOffsets();
        resolver.Body = body;
    }

    private static FieldDef CreateRvaField(TypeDef vmType, ModuleDef dest, string name, byte[] data)
    {
        var dataType = new TypeDefUser(
            name + "Data",
            FrameworkReferences.Type(dest, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            ClassLayout = new ClassLayoutUser(1, (uint)data.Length)
        };
        vmType.NestedTypes.Add(dataType);

        var field = new FieldDefUser(
            name,
            new FieldSig(new ValueTypeSig(dataType)),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = data
        };
        vmType.Fields.Add(field);
        return field;
    }

    private static ITypeDefOrRef DeclaringType(IMemberRef member) =>
        member.DeclaringType
        ?? throw new InvalidOperationException(
            $"Virtualization failed: '{member.FullName}' has no declaring type for Get*FromHandle.");

    private static TypeRef CorlibRef(ModuleDef dest, string ns, string name) =>
        FrameworkReferences.Type(dest, ns, name);

    private static byte[] ReadEmbeddedBytes()
    {
        using var stream = typeof(VmImporter).Assembly.GetManifestResourceStream(EmbeddedName);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"Virtualization failed: embedded resource '{EmbeddedName}' was not found.");
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static bool IsCorlibAssembly(UTF8String? name)
    {
        var simple = UTF8String.ToSystemStringOrEmpty(name);
        return simple is "netstandard" or "System.Runtime" or "mscorlib" or "System.Private.CoreLib";
    }

    private sealed class CopiedMemberMapper : ImportMapper
    {
        private readonly ModuleDef _dest;
        private readonly Dictionary<IDnlibDef, IDnlibDef> _map;

        public CopiedMemberMapper(ModuleDef dest, Dictionary<IDnlibDef, IDnlibDef> map)
        {
            _dest = dest;
            _map = map;
        }

        public override ITypeDefOrRef? Map(ITypeDefOrRef source)
        {
            if (source is TypeDef typeDef && _map.TryGetValue(typeDef, out var mapped))
                return (TypeDef)mapped;

            if (source is TypeRef typeRef && IsCorlibAssembly(typeRef.DefinitionAssembly?.Name))
                return FrameworkReferences.Type(_dest, typeRef.Namespace, typeRef.Name);

            return null;
        }

        public override IField? Map(FieldDef source) =>
            _map.TryGetValue(source, out var mapped) ? (FieldDef)mapped : null;

        public override IMethod? Map(MethodDef source) =>
            _map.TryGetValue(source, out var mapped) ? (MethodDef)mapped : null;
    }
}
