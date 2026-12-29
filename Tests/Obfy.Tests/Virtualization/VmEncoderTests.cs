using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Virtualization;
using Shouldly;

namespace Obfy.Tests.Virtualization;

public class VmEncoderTests
{
    private static readonly IReadOnlyDictionary<MethodDef, int> EmptyIds =
        new Dictionary<MethodDef, int>();

    [Fact]
    public void TryEncode_SimpleAdd_FusesLdarg0Ldarg1AddAndRet()
    {
        var encoded = Encode(body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        });
        encoded.ShouldNotBeNull();
        encoded.Code[0].ShouldBe((byte)VmOp.Ldarg0Ldarg1Add);
        encoded.Code[1].ShouldBe((byte)VmOp.Ret);
    }

    [Fact]
    public void TryEncode_AddWithHigherArg_WritesUnfusedLdargAndAdd()
    {
        var encoded = Encode(
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 3);
        encoded.Code[0].ShouldBe((byte)VmOp.Ldarg);
        encoded.Code[1].ShouldBe((byte)0);
        encoded.Code[2].ShouldBe((byte)VmOp.Ldarg);
        encoded.Code[3].ShouldBe((byte)2);
        encoded.Code[4].ShouldBe((byte)VmOp.Add);
        encoded.Code[5].ShouldBe((byte)VmOp.Ret);
    }

    [Fact]
    public void TryEncode_UnsignedCompare_Succeeds()
    {
        Encode(body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Cgt_Un));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }).Code[4].ShouldBe((byte)VmOp.CgtUn);
    }

    [Fact]
    public void TryEncode_InstanceMethod_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "Inst",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_7));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
    }

    [Fact]
    public void TryEncode_Ldstr_NonEmptyRoutesToStringPool()
    {
        var encoded = Encode(
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "hi"));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 0);
        encoded.Code[0].ShouldBe((byte)VmOp.LdstrPool);
        var idx = BitConverter.ToUInt16(encoded.Code, 1);
        idx.ShouldBe((ushort)0);
        Encoding.UTF8.GetString(encoded.Tables.StringPool[idx]).ShouldBe("hi");
    }

    [Fact]
    public void TryEncode_CallToVirtualizedStatic_WritesCallVm()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var inner = CreateInt32Method(type, "Inner", 1);
        inner.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        inner.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        var caller = CreateInt32Method(type, "Caller", 1);
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, inner));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        var ids = new Dictionary<MethodDef, int> { [inner] = 7 };

        VmEncoder.TryEncode(caller, ids, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.CallVm);
        BitConverter.ToUInt16(code, 3).ShouldBe((ushort)7);
        code[5].ShouldBe((byte)1);
        VmIsa.EncodedSize(code, 2).ShouldBe(4);
    }

    [Fact]
    public void EncodedSize_LdstrAndCallVm_MatchesLockedWidths()
    {
        var ldstr = Encode(
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "hi"));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 0);
        VmIsa.EncodedSize(ldstr.Code, 0).ShouldBe(3);
        VmIsa.EncodedSize(ldstr.Code, 3).ShouldBe(1);
        VmIsa.EncodedSize([(byte)VmOp.Ldstr, 2, 0, (byte)'h', (byte)'i'], 0).ShouldBe(5);

        var ldcI8 = new byte[] { (byte)VmOp.LdcI8, 1, 0, 0, 0, 0, 0, 0, 0 };
        VmIsa.EncodedSize(ldcI8, 0).ShouldBe(9);
        VmIsa.EncodedSize([(byte)VmOp.Ldarg, 0], 0).ShouldBe(2);
        VmIsa.EncodedSize([(byte)VmOp.LdcI4, 1, 0, 0, 0], 0).ShouldBe(5);
        VmIsa.EncodedSize([(byte)VmOp.Call, 0, 0], 0).ShouldBe(3);
        VmIsa.EncodedSize([(byte)VmOp.Add], 0).ShouldBe(1);
    }

    [Fact]
    public void TryEncode_Callvirt_WritesCallNotCallVm()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var virt = new MethodDefUser(
            "M",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig);
        virt.Body = new CilBody();
        virt.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        virt.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(virt);

        var caller = new MethodDefUser(
            "Caller",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, new ClassSig(type)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        caller.Body = new CilBody();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, virt));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(caller);

        var ids = new Dictionary<MethodDef, int> { [virt] = 7 };
        VmEncoder.TryEncode(caller, ids, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.Callvirt);
        code.ShouldNotContain((byte)VmOp.CallVm);
    }

    [Fact]
    public void TryEncode_Switch_WritesJumpTable()
    {
        var encoded = Encode(
            body =>
            {
                var case0 = Instruction.Create(OpCodes.Ldc_I4, 10);
                var case1 = Instruction.Create(OpCodes.Ldc_I4, 20);
                var ret = Instruction.Create(OpCodes.Ret);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Switch, new[] { case0, case1 }));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
                body.Instructions.Add(ret);
                body.Instructions.Add(case0);
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                body.Instructions.Add(case1);
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 1);

        encoded.Code[2].ShouldBe((byte)VmOp.Switch);
        BitConverter.ToUInt16(encoded.Code, 3).ShouldBe((ushort)2);
        VmIsa.EncodedSize(encoded.Code, 2).ShouldBe(7);
        var target0 = BitConverter.ToUInt16(encoded.Code, 5);
        var target1 = BitConverter.ToUInt16(encoded.Code, 7);
        encoded.Code[target0].ShouldBe((byte)VmOp.LdcI4Pool);
        encoded.Tables.ConstantPool[BitConverter.ToUInt16(encoded.Code, target0 + 1)].ShouldBe(10L);
        encoded.Code[target1].ShouldBe((byte)VmOp.LdcI4Pool);
        encoded.Tables.ConstantPool[BitConverter.ToUInt16(encoded.Code, target1 + 1)].ShouldBe(20L);
    }

    [Fact]
    public void TryEncode_EhFilter_EncodesCleanly()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = CreateInt32Method(type, "WithFilterEh", 0);
        var local = new Local(module.CorLibTypes.Int32);
        method.Body.Variables.Add(local);

        var tryStart = Instruction.Create(OpCodes.Ldc_I4_1);
        var filterStart = Instruction.Create(OpCodes.Pop);
        var handlerStart = Instruction.Create(OpCodes.Pop);
        var afterAll = Instruction.Create(OpCodes.Ldloc_0);

        method.Body.Instructions.Add(tryStart);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterAll));
        method.Body.Instructions.Add(filterStart);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Endfilter));
        method.Body.Instructions.Add(handlerStart);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Stloc_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterAll));
        method.Body.Instructions.Add(afterAll);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter)
        {
            TryStart = tryStart,
            TryEnd = filterStart,
            FilterStart = filterStart,
            HandlerStart = handlerStart,
            HandlerEnd = afterAll
        });

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out _, out _, out var clauses, out var skipReason)
            .ShouldBeTrue(skipReason);
        clauses.Length.ShouldBe(1);
        clauses[0].Kind.ShouldBe(VmEhClause.KindFilter);
    }

    [Fact]
    public void TryEncode_Generic_DirectEncodes_CompoundSkips()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var direct = CreateInt32Method(type, "GenDirect", 0);
        direct.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        direct.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        direct.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        VmEncoder.TryEncode(direct, EmptyIds, new VmMemberTables(), out _, out var directSkip)
            .ShouldBeTrue(directSkip);

        var listType = new TypeRefUser(module, "System.Collections.Generic", "List`1", module.CorLibTypes.AssemblyRef);
        var compoundSig = MethodSig.CreateStatic(
            module.CorLibTypes.Int32,
            new GenericInstSig(new ClassSig(listType), new GenericMVar(0)));
        compoundSig.GenParamCount = 1;
        var compound = new MethodDefUser("GenCompound", compoundSig, MethodImplAttributes.IL, MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        compound.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        compound.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        compound.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(compound);

        VmEncoder.TryEncode(compound, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.Generic);
    }

    [Fact]
    public void TryEncode_Ctor_Skips()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var ctor = new MethodDefUser(
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.HideBySig |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        ctor.Body = new CilBody();
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(ctor);

        VmEncoder.TryEncode(ctor, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.Constructor);
    }

    [Fact]
    public void TryEncode_ByRefParam_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "ByRef",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, new ByRefSig(module.CorLibTypes.Int32)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_RefReturn_Skips()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "ByRefRet",
            MethodSig.CreateStatic(new ByRefSig(module.CorLibTypes.Int32), new ByRefSig(module.CorLibTypes.Int32)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.ByRef);
    }

    [Fact]
    public void TryEncode_CallToVirtualInstance_Skips()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var virtualMethod = new MethodDefUser(
            "V",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Virtual);
        virtualMethod.Body = new CilBody();
        virtualMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        virtualMethod.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(virtualMethod);

        var caller = new MethodDefUser(
            "UseBase",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Virtual);
        caller.Body = new CilBody();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualMethod));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(caller);

        VmEncoder.TryEncode(caller, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.VirtualBaseCall);
    }

    [Fact]
    public void TryEncode_UnresolvedInstanceCall_Skips()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var missing = new TypeRefUser(module, "Other", "Base", module.CorLibTypes.AssemblyRef);
        missing.ResolveTypeDef().ShouldBeNull();
        var callee = new MemberRefUser(
            module,
            "F",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            missing);
        callee.ResolveMethodDef().ShouldBeNull();

        var caller = new MethodDefUser(
            "Use",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public);
        caller.Body = new CilBody();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, callee));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(caller);

        VmEncoder.TryEncode(caller, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.VirtualBaseCall);
    }

    [Fact]
    public void TryEncode_UnresolvedStaticCall_StaysEligible()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var missing = new TypeRefUser(module, "Other", "Helpers", module.CorLibTypes.AssemblyRef);
        var callee = new MemberRefUser(
            module,
            "F",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            missing);

        var caller = new MethodDefUser(
            "Use",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        caller.Body = new CilBody();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, callee));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(caller);

        VmEncoder.TryEncode(caller, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_UnresolvedCallvirt_StaysEligible()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var missing = new TypeRefUser(module, "Other", "Base", module.CorLibTypes.AssemblyRef);
        var callee = new MemberRefUser(
            module,
            "F",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            missing);

        var caller = new MethodDefUser(
            "Use",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public);
        caller.Body = new CilBody();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, callee));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(caller);

        VmEncoder.TryEncode(caller, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_MaxStackAboveVmLimit_Skips()
    {
        EncodeSkip(
            body =>
            {
                body.MaxStack = 65;
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 0).ShouldBe(VmSkipReasons.StackTooDeep);
    }

    [Fact]
    public void TryEncode_SpanParam_UnresolvedTypeRef_SkipsByRef()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var spanRef = new TypeRefUser(module, "System", "Span`1", module.CorLibTypes.AssemblyRef);
        spanRef.ResolveTypeDef().ShouldBeNull();
        var spanInt = new GenericInstSig(new ValueTypeSig(spanRef), module.CorLibTypes.Int32);
        var method = new MethodDefUser(
            "TakesSpan",
            MethodSig.CreateStatic(module.CorLibTypes.Void, spanInt),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.ByRef);
    }

    [Fact]
    public void TryEncode_CustomStructLocal_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var structType = new TypeDefUser(
            "S",
            new TypeRefUser(module, "System", "ValueType", module.CorLibTypes.AssemblyRef))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Sealed |
                         TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit
        };
        module.Types.Add(structType);
        var method = CreateInt32Method(type, "WithStruct", 0);
        method.Body.Variables.Add(new Local(new ValueTypeSig(structType)));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_CustomStructParam_Static_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var structType = CreateCustomStruct(module, "Point");
        var method = new MethodDefUser(
            "TakesPoint",
            MethodSig.CreateStatic(module.CorLibTypes.Void, new ValueTypeSig(structType)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_CustomStructParam_Instance_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var structType = CreateCustomStruct(module, "Point");
        var method = new MethodDefUser(
            "TakesPoint",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new ValueTypeSig(structType)),
            MethodImplAttributes.IL,
            MethodAttributes.Public);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_CustomStructReturn_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var structType = CreateCustomStruct(module, "Point");
        var method = new MethodDefUser(
            "MakePoint",
            MethodSig.CreateStatic(new ValueTypeSig(structType)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody { InitLocals = true };
        var pointLocal = new Local(new ValueTypeSig(structType));
        method.Body.Variables.Add(pointLocal);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldloca_S, pointLocal));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Initobj, structType));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldloc_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_NullableIntReturn_Encodes()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var nullableRef = new TypeRefUser(module, "System", "Nullable`1", module.CorLibTypes.AssemblyRef);
        var nullableInt = new GenericInstSig(new ValueTypeSig(nullableRef), module.CorLibTypes.Int32);
        var method = new MethodDefUser(
            "Bar",
            MethodSig.CreateStatic(nullableInt, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
        skipReason.ShouldBeNull();
    }

    [Fact]
    public void TryEncode_ClosedGenericCall_ListAdd_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var listType = new TypeRefUser(module, "System.Collections.Generic", "List`1", module.CorLibTypes.AssemblyRef);
        var listInt = new TypeSpecUser(new GenericInstSig(new ClassSig(listType), module.CorLibTypes.Int32));
        var add = new MemberRefUser(
            module,
            "Add",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Int32),
            listInt);
        var method = CreateInt32Method(type, "Caller", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, add));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_ClosedGenericCall_ArrayEmpty_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var arrayType = new TypeRefUser(module, "System", "Array", module.CorLibTypes.AssemblyRef);
        var empty = new MemberRefUser(
            module,
            "Empty",
            MethodSig.CreateStaticGeneric(1, new SZArraySig(new GenericMVar(0))),
            arrayType);
        var spec = new MethodSpecUser(empty, new GenericInstMethodSig(module.CorLibTypes.Int32));
        var method = CreateInt32Method(type, "Caller", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Call, spec));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_OpenGenericCall_Skips()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var arrayType = new TypeRefUser(module, "System", "Array", module.CorLibTypes.AssemblyRef);
        var empty = new MemberRefUser(
            module,
            "Empty",
            MethodSig.CreateStaticGeneric(1, new SZArraySig(new GenericMVar(0))),
            arrayType);
        var openSpec = new MethodSpecUser(empty, new GenericInstMethodSig(new GenericMVar(0)));
        var method = CreateInt32Method(type, "Caller", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Call, openSpec));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.UnsupportedOpcode);
    }

    [Fact]
    public void TryEncode_ClosedGenericNewobj_ListInt_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var listType = new TypeRefUser(module, "System.Collections.Generic", "List`1", module.CorLibTypes.AssemblyRef);
        var listInt = new TypeSpecUser(new GenericInstSig(new ClassSig(listType), module.CorLibTypes.Int32));
        var ctor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            listInt);
        var method = CreateInt32Method(type, "Make", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_UnresolvedValueTypeParam_SkipsByRef()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var other = new AssemblyRefUser("OtherLib", new Version(1, 0, 0, 0));
        var extStruct = new TypeRefUser(module, "OtherNs", "Blob", other);
        extStruct.ResolveTypeDef().ShouldBeNull();
        var method = new MethodDefUser(
            "TakesBlob",
            MethodSig.CreateStatic(module.CorLibTypes.Void, new ValueTypeSig(extStruct)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.ByRef);
    }

    [Fact]
    public void TryEncode_ValuetypeNewobj_Succeeds()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var structType = new TypeDefUser(
            "S",
            new TypeRefUser(module, "System", "ValueType", module.CorLibTypes.AssemblyRef))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Sealed |
                         TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit
        };
        module.Types.Add(structType);
        var ctor = new MethodDefUser(
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.HideBySig |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        ctor.Body = new CilBody();
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        structType.Methods.Add(ctor);

        var method = CreateInt32Method(type, "Make", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeTrue(skipReason);
    }

    [Fact]
    public void TryEncode_UnsupportedOpcode_Skips()
    {
        EncodeSkip(body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
            body.Instructions.Add(Instruction.Create(OpCodes.Localloc));
            body.Instructions.Add(Instruction.Create(OpCodes.Pop));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }).ShouldBe(VmSkipReasons.UnsupportedOpcode);
    }

    [Fact]
    public void TryEncode_StackHeightMismatch_Skips()
    {
        EncodeSkip(body =>
        {
            var end = Instruction.Create(OpCodes.Ret);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, end));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Br, end));
            body.Instructions.Add(end);
        }, paramCount: 1).ShouldBe(VmSkipReasons.StackHeightMismatch);
    }

    [Fact]
    public void Select_IsDeterministicAndRespectsMaxMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var c = CreateAdd(type, "C");
        var a = CreateAdd(type, "A");
        var b = CreateAdd(type, "B");

        var selected = VmEncoder.Select(new[] { c, a, b }, maxMethods: 2);

        selected.Count.ShouldBe(2);
        selected[0].Name.String.ShouldBe("A");
        selected[1].Name.String.ShouldBe("B");
    }

    [Fact]
    public void TryEncode_LdcI8_WritesFirstOpcode()
    {
        Encode(
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I8, 1L));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 0).Code[0].ShouldBe((byte)VmOp.LdcI8);
    }

    [Fact]
    public void TryEncode_LdcR4_WritesFirstOpcode()
    {
        Encode(
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_R4, 1f));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 0).Code[0].ShouldBe((byte)VmOp.LdcR4);
    }

    [Fact]
    public void TryEncode_LdcR8_WritesFirstOpcode()
    {
        Encode(
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_R8, 1d));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            },
            paramCount: 0).Code[0].ShouldBe((byte)VmOp.LdcR8);
    }

    [Fact]
    public void TryEncode_Newobj_WritesFirstOpcodeAndInternsCtor()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var ctor = CreateEmptyCtor(type);
        var method = CreateInt32Method(type, "Make", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, EmptyIds, tables, out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[0].ShouldBe((byte)VmOp.Newobj);
        tables.Methods.Count.ShouldBe(1);
    }

    [Fact]
    public void TryEncode_Ldfld_WritesLdfld()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var field = new FieldDefUser(
            "N",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Public);
        type.Fields.Add(field);
        var method = new MethodDefUser(
            "GetN",
            MethodSig.CreateInstance(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldfld, field));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, EmptyIds, tables, out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.Ldfld);
        tables.Fields.Count.ShouldBe(1);
    }

    [Fact]
    public void TryEncode_Box_WritesBox()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = CreateInt32Method(type, "BoxIt", 1);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(
            OpCodes.Box, module.CorLibTypes.Int32.ToTypeDefOrRef()));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, EmptyIds, tables, out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.Box);
        tables.Types.Count.ShouldBe(1);
    }

    [Fact]
    public void TryEncode_UnboxAny_WritesUnboxAny()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "Unbox",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Object),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(
            OpCodes.Unbox_Any, module.CorLibTypes.Int32.ToTypeDefOrRef()));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.UnboxAny);
    }

    [Fact]
    public void TryEncode_Castclass_WritesCastclass()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "Cast",
            MethodSig.CreateStatic(new ClassSig(type), module.CorLibTypes.Object),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Castclass, type));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.Castclass);
    }

    [Fact]
    public void TryEncode_Isinst_WritesIsinst()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "AsC",
            MethodSig.CreateStatic(new ClassSig(type), module.CorLibTypes.Object),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Isinst, type));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.Isinst);
    }

    [Fact]
    public void TryEncode_Newarr_WritesNewarr()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = CreateInt32Method(type, "Arr", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        method.Body.Instructions.Add(Instruction.Create(
            OpCodes.Newarr, module.CorLibTypes.Int32.ToTypeDefOrRef()));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, EmptyIds, tables, out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[0].ShouldBe((byte)VmOp.LdcI4Pool);
        tables.ConstantPool[BitConverter.ToUInt16(code, 1)].ShouldBe(2L);
        code[3].ShouldBe((byte)VmOp.Newarr);
        tables.Types.Count.ShouldBe(1);
    }

    [Fact]
    public void TryEncode_Ldlen_WritesLdlenAndConvI4()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "Len",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, new SZArraySig(module.CorLibTypes.Int32)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[2].ShouldBe((byte)VmOp.Ldlen);
        code[3].ShouldBe((byte)VmOp.ConvI4);
    }

    [Fact]
    public void TryEncode_LdelemRef_WritesLdelemRef()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "Get",
            MethodSig.CreateStatic(module.CorLibTypes.Object, new SZArraySig(module.CorLibTypes.Object)),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[7].ShouldBe((byte)VmOp.LdelemRef);
    }

    [Fact]
    public void TryEncode_Throw_AllowsThrowAsLastOpcode()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var ex = new TypeRefUser(module, "System", "Exception", module.CorLibTypes.AssemblyRef);
        var exCtor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            ex);
        var method = CreateInt32Method(type, "Fail", 0);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Newobj, exCtor));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue();
        skipReason.ShouldBeNull();
        code[0].ShouldBe((byte)VmOp.Newobj);
        code[^1].ShouldBe((byte)VmOp.Throw);
    }

    [Fact]
    public void TryEncode_Br_WritesLittleEndianOffsetFromMethodStart()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = new MethodDefUser(
            "M",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody()
        };
        type.Methods.Add(method);
        var end = Instruction.Create(OpCodes.Ret);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Br, end));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        method.Body.Instructions.Add(end);

        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out var code, out var skipReason)
            .ShouldBeTrue($"expected encode to succeed, skipReason={skipReason}");
        skipReason.ShouldBeNull();
        code[0].ShouldBe((byte)VmOp.Br);
        code[8].ShouldBe((byte)VmOp.SyncRoll);
        BitConverter.ToUInt16(code, 1).ShouldBe((ushort)9);
        code[9].ShouldBe((byte)VmOp.Ret);
    }

    private static EncodeResult Encode(Action<CilBody> fill, int paramCount = 2)
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = CreateInt32Method(type, "M", paramCount);
        fill(method.Body);
        var tables = new VmMemberTables();
        VmEncoder.TryEncode(method, EmptyIds, tables, out var code, out var skipReason)
            .ShouldBeTrue($"expected encode to succeed, skipReason={skipReason}");
        skipReason.ShouldBeNull();
        return new EncodeResult(code, tables);
    }

    private static string? EncodeSkip(Action<CilBody> fill, int paramCount = 2)
    {
        var module = CreateTestModule();
        var type = CreateTestType(module);
        var method = CreateInt32Method(type, "M", paramCount);
        fill(method.Body);
        VmEncoder.TryEncode(method, EmptyIds, new VmMemberTables(), out _, out var skipReason)
            .ShouldBeFalse();
        return skipReason;
    }

    private static MethodDef CreateAdd(TypeDef type, string name)
    {
        var method = CreateInt32Method(type, name, 2);
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Add));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        return method;
    }

    private static MethodDef CreateEmptyCtor(TypeDef type)
    {
        var ctor = new MethodDefUser(
            ".ctor",
            MethodSig.CreateInstance(type.Module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.HideBySig |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        ctor.Body = new CilBody();
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(ctor);
        return ctor;
    }

    private static ModuleDef CreateTestModule()
    {
        var module = new ModuleDefUser(
            "TestAssembly",
            Guid.NewGuid(),
            AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var assembly = new AssemblyDefUser("TestAssembly", new Version(1, 0, 0, 0));
        assembly.Modules.Add(module);
        return module;
    }

    private static TypeDef CreateTestType(ModuleDef module)
    {
        var typeDef = new TypeDefUser("TestNamespace", "Lib", module.CorLibTypes.Object.ToTypeDefOrRef())
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(typeDef);
        return typeDef;
    }

    private static TypeDef CreateCustomStruct(ModuleDef module, string name)
    {
        var structType = new TypeDefUser(
            name,
            new TypeRefUser(module, "System", "ValueType", module.CorLibTypes.AssemblyRef))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Sealed |
                         TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit
        };
        module.Types.Add(structType);
        return structType;
    }

    private static MethodDef CreateInt32Method(TypeDef type, string name, int paramCount)
    {
        var types = Enumerable.Repeat(type.Module.CorLibTypes.Int32, paramCount).ToArray();
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.Int32, types),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        method.Body = new CilBody();
        type.Methods.Add(method);
        return method;
    }

    private sealed record EncodeResult(byte[] Code, VmMemberTables Tables);
}
