using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;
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
        int idMask = 0,
        IReadOnlyList<bool>? fieldIsStatic = null,
        bool staticDispatchOnly = false,
        IReadOnlyList<TypeSig>? returnTypeSigs = null,
        IReadOnlyList<TypeSig>? argumentTypeSigs = null,
        IReadOnlyList<byte>? methodCallFlags = null,
        byte[]? strPoolBlob = null,
        byte[]? constPoolBlob = null,
        byte[]? poolKey = null,
        byte poolKeyMask = 0,
        int[]? ehStarts = null,
        int[]? ehTable = null,
        byte[]? seed = null,
        IReadOnlyList<int>? localKindCounts = null,
        IReadOnlyList<byte>? localKinds = null,
        byte[]? cloneEncodedByCanonical = null,
        bool nativeVm = false)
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
        if (fieldIsStatic is not null && fieldIsStatic.Count != fields.Count)
            throw new ArgumentException("fieldIsStatic length must match fields.", nameof(fieldIsStatic));
        if (returnTypeSigs is not null && returnTypeSigs.Count != returnTypes.Count)
            throw new ArgumentException("returnTypeSigs length must match returnTypes.", nameof(returnTypeSigs));
        if (argumentTypeSigs is not null && argumentTypeSigs.Count != argumentTypes.Count)
            throw new ArgumentException("argumentTypeSigs length must match argumentTypes.", nameof(argumentTypeSigs));
        if (methodCallFlags is not null && methodCallFlags.Count != methods.Count)
            throw new ArgumentException("methodCallFlags length must match methods.", nameof(methodCallFlags));
        if (localKindCounts is not null)
        {
            if (localKindCounts.Count != starts.Length)
                throw new ArgumentException("localKindCounts length must match starts.", nameof(localKindCounts));
            var declaredLocals = 0;
            foreach (var count in localKindCounts)
            {
                if (count < 0)
                    throw new ArgumentException("localKindCounts cannot be negative.", nameof(localKindCounts));
                declaredLocals += count;
            }
            if (declaredLocals > (localKinds?.Count ?? 0))
                throw new ArgumentException("localKinds length must be at least the sum of localKindCounts.", nameof(localKinds));
        }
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

        var effectiveStaticOnly = staticDispatchOnly || context.Settings.RuntimeProfile != RuntimeProfile.Default;
        var dest = context.RequireModule();
        var vmType = CopyVmType(dest);
        RetargetCorlib(vmType, dest);
        var effectiveSeed = seed is { Length: > 0 }
            ? seed
            : DeriveDispatchSeed(opMap, xorKey, starts, idMask);
        var handlerPerm = VmSeed.CreateHandlerPermutation(effectiveSeed);
        if (nativeVm)
            ReplaceRunWithNativeBridge(vmType);
        else
            MutateInterpreterDispatch(vmType, effectiveSeed, handlerPerm);
        ReplaceCctor(
            context, vmType, dest, code, starts, opMap, xorKey, methods, fields, fieldIsStatic, types, returnTypes,
            argumentTypes, argumentCounts, localCounts, maxStacks, opMapMask, xorKeyMask, idMask, effectiveStaticOnly,
            returnTypeSigs, argumentTypeSigs, methodCallFlags, handlerPerm,
            strPoolBlob ?? Array.Empty<byte>(),
            constPoolBlob ?? Array.Empty<byte>(),
            poolKey,
            poolKeyMask,
            ehStarts ?? Array.Empty<int>(),
            ehTable ?? Array.Empty<int>(),
            localKindCounts,
            localKinds,
            effectiveSeed,
            cloneEncodedByCanonical,
            nativeVm);
        if (!nativeVm)
            StripNativeVmBridge(vmType);
        RuntimeInjection.Register(context, vmType, RuntimeHelperOptions.Interpreter);
        return vmType;
    }

    public static void WriteStub(MethodDef method, MethodDef run, int id, int idMask = 0, int prologueInstructionCount = 0)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(run);
        var module = method.Module
            ?? throw new InvalidOperationException("Virtualization failed: stub method has no module.");

        List<Instruction>? prologue = null;
        if (prologueInstructionCount > 0 && method.Body is { } origBody && prologueInstructionCount <= origBody.Instructions.Count)
        {
            prologue = new List<Instruction>(prologueInstructionCount);
            for (var p = 0; p < prologueInstructionCount; p++)
                prologue.Add(new Instruction(origBody.Instructions[p].OpCode, origBody.Instructions[p].Operand));
        }

        var argc = method.Parameters.Count;
        var hasByRef = false;
        for (var i = 0; i < argc; i++)
        {
            if (method.Parameters[i].Type.RemovePinnedAndModifiers() is ByRefSig)
            {
                hasByRef = true;
                break;
            }
        }

        if (!hasByRef)
        {
            var body = new CilBody { MaxStack = 8 };
            if (prologue is not null)
            {
                foreach (var pi in prologue)
                    body.Instructions.Add(pi);
            }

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
                if (paramType is not null && (paramType.IsValueType || paramType is GenericVar or GenericMVar))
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
            else if (VmStaticDispatchRules.IsUIntPtrSig(ret))
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, module.CorLibTypes.IntPtr.ToTypeDefOrRef()));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            }
            else if (ret.IsValueType || ret is GenericVar or GenericMVar)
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
            return;
        }

        WriteByRefStub(method, run, module, id, idMask, prologue);
    }

    private static void WriteByRefStub(
        MethodDef method,
        MethodDef run,
        ModuleDef module,
        int id,
        int idMask,
        List<Instruction>? prologue = null)
    {
        var argc = method.Parameters.Count;
        var body = new CilBody { InitLocals = true, MaxStack = 8 };
        if (prologue is not null)
        {
            foreach (var pi in prologue)
                body.Instructions.Add(pi);
        }

        var argsLocal = new Local(new SZArraySig(module.CorLibTypes.Object));
        body.Variables.Add(argsLocal);

        var ret = method.MethodSig?.RetType.RemovePinnedAndModifiers();
        var isVoid = ret is null || ret.ElementType == ElementType.Void;
        Local? retLocal = null;
        if (!isVoid)
        {
            retLocal = new Local(ret!);
            body.Variables.Add(retLocal);
        }

        body.Instructions.Add(Instruction.CreateLdcI4(argc));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Object.ToTypeDefOrRef()));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, argsLocal));

        for (var i = 0; i < argc; i++)
        {
            var param = method.Parameters[i];
            var paramType = param.Type.RemovePinnedAndModifiers();
            if (paramType is ByRefSig byRef)
            {
                var elemSig = byRef.Next.RemovePinnedAndModifiers() ?? byRef.Next;
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, param));
                EmitLoadIndirect(body, elemSig);
                if (elemSig.IsValueType || elemSig is GenericVar or GenericMVar)
                    body.Instructions.Add(Instruction.Create(OpCodes.Box, elemSig.ToTypeDefOrRef()));
                body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
            }
            else
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, param));
                if (paramType is not null && (paramType.IsValueType || paramType is GenericVar or GenericMVar))
                    body.Instructions.Add(Instruction.Create(OpCodes.Box, paramType.ToTypeDefOrRef()));
                body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
            }
        }

        var tryStart = Instruction.CreateLdcI4(id ^ idMask);
        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, run));

        if (isVoid)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        }
        else if (VmStaticDispatchRules.IsUIntPtrSig(ret))
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, module.CorLibTypes.IntPtr.ToTypeDefOrRef()));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLocal!));
        }
        else if (ret!.IsValueType || ret is GenericVar or GenericMVar)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, ret.ToTypeDefOrRef()));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLocal!));
        }
        else
        {
            if (ret.ElementType != ElementType.Object)
                body.Instructions.Add(Instruction.Create(OpCodes.Castclass, ret.ToTypeDefOrRef()));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLocal!));
        }

        var exitAnchor = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, exitAnchor));

        var finallyStart = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(finallyStart);

        for (var i = 0; i < argc; i++)
        {
            var param = method.Parameters[i];
            if (param.Type.RemovePinnedAndModifiers() is not ByRefSig byRef)
                continue;

            var elemSig = byRef.Next.RemovePinnedAndModifiers() ?? byRef.Next;
            if (elemSig is GenericVar or GenericMVar)
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, param));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, elemSig.ToTypeDefOrRef()));
                body.Instructions.Add(Instruction.Create(OpCodes.Stobj, elemSig.ToTypeDefOrRef()));
            }
            else if (VmStaticDispatchRules.IsNullableSig(elemSig))
            {
                // Nullable<T> boxes null for HasValue == false; always unbox.any + stobj even when null.
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, param));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, elemSig.ToTypeDefOrRef()));
                EmitStoreIndirect(body, elemSig);
            }
            else if (elemSig.IsValueType)
            {
                var skipWrite = Instruction.Create(OpCodes.Nop);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, skipWrite));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, param));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                if (VmStaticDispatchRules.IsUIntPtrSig(elemSig))
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, module.CorLibTypes.IntPtr.ToTypeDefOrRef()));
                    body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
                }
                else
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, elemSig.ToTypeDefOrRef()));
                }
                EmitStoreIndirect(body, elemSig);
                body.Instructions.Add(skipWrite);
            }
            else
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, param));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, argsLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(i));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                if (elemSig.ElementType != ElementType.Object)
                    body.Instructions.Add(Instruction.Create(OpCodes.Castclass, elemSig.ToTypeDefOrRef()));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
            }
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Endfinally));
        body.Instructions.Add(exitAnchor);
        if (!isVoid)
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, retLocal!));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = exitAnchor
        });
        body.UpdateInstructionOffsets();
        method.Body = body;
    }

    private static void EmitLoadIndirect(CilBody body, TypeSig elemSig)
    {
        switch (elemSig.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.U1:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_U1));
                break;
            case ElementType.I1:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_I1));
                break;
            case ElementType.Char:
            case ElementType.U2:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_U2));
                break;
            case ElementType.I2:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_I2));
                break;
            case ElementType.I4:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_I4));
                break;
            case ElementType.U4:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_U4));
                break;
            case ElementType.I8:
            case ElementType.U8:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_I8));
                break;
            case ElementType.I:
            case ElementType.U:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_I));
                break;
            case ElementType.R4:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_R4));
                break;
            case ElementType.R8:
                body.Instructions.Add(Instruction.Create(OpCodes.Ldind_R8));
                break;
            default:
                if (elemSig.IsValueType || elemSig is GenericVar or GenericMVar)
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldobj, elemSig.ToTypeDefOrRef()));
                else
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                break;
        }
    }

    private static void EmitStoreIndirect(CilBody body, TypeSig elemSig)
    {
        switch (elemSig.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.I1:
            case ElementType.U1:
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_I1));
                break;
            case ElementType.Char:
            case ElementType.I2:
            case ElementType.U2:
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_I2));
                break;
            case ElementType.I4:
            case ElementType.U4:
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_I4));
                break;
            case ElementType.I8:
            case ElementType.U8:
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_I8));
                break;
            case ElementType.I:
            case ElementType.U:
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_I));
                break;
            case ElementType.R4:
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_R4));
                break;
            case ElementType.R8:
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_R8));
                break;
            default:
                if (elemSig.IsValueType || elemSig is GenericVar or GenericMVar)
                    body.Instructions.Add(Instruction.Create(OpCodes.Stobj, elemSig.ToTypeDefOrRef()));
                else
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                break;
        }
    }

    private static byte[] DeriveDispatchSeed(byte[] opMap, byte[] xorKey, int[] starts, int idMask)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(opMap);
        hash.AppendData(xorKey);
        Span<byte> intBuf = stackalloc byte[4];
        for (var i = 0; i < starts.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(intBuf, starts[i]);
            hash.AppendData(intBuf);
        }

        BinaryPrimitives.WriteInt32LittleEndian(intBuf, idMask);
        hash.AppendData(intBuf);
        return hash.GetHashAndReset();
    }

    private static void MutateInterpreterDispatch(TypeDef vmType, byte[] seed, int[] handlerPerm)
    {
        var runMethod = vmType.FindMethod("Run")
            ?? throw new InvalidOperationException("Virtualization failed: Obfy.Runtime.Vm.Run was not found after import.");
        var faultMethod = vmType.FindMethod("Fault")
            ?? throw new InvalidOperationException("Virtualization failed: Obfy.Runtime.Vm.Fault was not found after import.");

        var body = runMethod.Body
            ?? throw new InvalidOperationException("Virtualization failed: Obfy.Runtime.Vm.Run has no body.");
        body.SimplifyBranches();

        Instruction? switchInstr = null;
        Instruction[]? origTargets = null;
        var switchIdx = -1;
        for (var i = 0; i < body.Instructions.Count; i++)
        {
            var instr = body.Instructions[i];
            if (instr.OpCode.Code == Code.Switch &&
                instr.Operand is Instruction[] targets &&
                (origTargets is null || targets.Length > origTargets.Length))
            {
                switchInstr = instr;
                origTargets = targets;
                switchIdx = i;
            }
        }

        if (switchInstr is null || origTargets is null || origTargets.Length != VmSeed.OpCount)
        {
            throw new InvalidOperationException(
                $"Virtualization failed: expected Vm.Run dispatch switch with {VmSeed.OpCount} targets, found {origTargets?.Length ?? 0}.");
        }

        // Insert unreachable decoy traps strictly inside the innermost try region enclosing the dispatch switch
        // so EH boundaries remain intact and hitting any bogus slot throws through Fault().
        var insertIdx = body.Instructions.Count;
        var bestSpan = int.MaxValue;
        foreach (var eh in body.ExceptionHandlers)
        {
            var tryStart = body.Instructions.IndexOf(eh.TryStart);
            var tryEnd = eh.TryEnd is null ? body.Instructions.Count : body.Instructions.IndexOf(eh.TryEnd);
            if (tryStart >= 0 && tryEnd > switchIdx && tryStart <= switchIdx && (tryEnd - tryStart) < bestSpan)
            {
                bestSpan = tryEnd - tryStart;
                insertIdx = tryEnd;
            }
        }

        var trapA = new Local(vmType.Module.CorLibTypes.Int32);
        var trapB = new Local(vmType.Module.CorLibTypes.Int32);
        body.Variables.Add(trapA);
        body.Variables.Add(trapB);
        body.InitLocals = true;
        body.MaxStack = Math.Max(body.MaxStack, (ushort)8);

        // Locate the live opcode local loaded right before the dispatch switch so both decoy traps
        // and cloned handlers bind to live VM execution state (AUD-016).
        Local? liveOpLocal = null;
        for (var back = switchIdx - 1; back >= Math.Max(0, switchIdx - 8); back--)
        {
            if (body.Instructions[back].IsLdloc())
            {
                var candidate = body.Instructions[back].GetLocal(body.Variables);
                if (candidate is not null &&
                    candidate.Type.RemovePinnedAndModifiers()?.ElementType is ElementType.I4 or ElementType.U1 or ElementType.I1 or ElementType.U2 or ElementType.I2 or ElementType.U4)
                {
                    liveOpLocal = candidate;
                    break;
                }
            }
        }

        var trapSeed = HMACSHA256.HashData(seed, Encoding.ASCII.GetBytes("poly-switch-trap"));
        var decoyAnchors = new Instruction[VmSeed.BogusSwitchSlotCount];
        var injectedInstructions = new List<Instruction>(VmSeed.BogusSwitchSlotCount * 16 + VmSeed.CloneSlotCount * 24);

        // Build live-state-integrated decoy trap blocks (kept <= 15 instructions each so Call Fault + Throw stay tight).
        for (var b = 0; b < VmSeed.BogusSwitchSlotCount; b++)
        {
            var k1 = BinaryPrimitives.ReadInt32LittleEndian(trapSeed.AsSpan((b * 2) % (trapSeed.Length - 4)));
            var k2 = (trapSeed[(b * 3 + 5) % trapSeed.Length] | 1) + b * 17;
            var start = liveOpLocal is not null
                ? Instruction.Create(OpCodes.Ldloc, liveOpLocal)
                : Instruction.Create(OpCodes.Ldarg_0);
            var faultBlock = Instruction.Create(OpCodes.Call, faultMethod);
            decoyAnchors[b] = start;

            injectedInstructions.Add(start);
            injectedInstructions.Add(Instruction.CreateLdcI4(k1));
            injectedInstructions.Add(Instruction.Create(OpCodes.Xor));
            injectedInstructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            injectedInstructions.Add(Instruction.Create(OpCodes.Add));
            injectedInstructions.Add(Instruction.Create(OpCodes.Stloc, trapA));
            injectedInstructions.Add(Instruction.Create(OpCodes.Ldloc, trapA));
            injectedInstructions.Add(Instruction.CreateLdcI4(k2));
            injectedInstructions.Add((b % 4) switch
            {
                0 => Instruction.Create(OpCodes.Xor),
                1 => Instruction.Create(OpCodes.Add),
                2 => Instruction.Create(OpCodes.Sub),
                _ => Instruction.Create(OpCodes.Mul)
            });
            injectedInstructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            injectedInstructions.Add(Instruction.Create(OpCodes.Or));
            injectedInstructions.Add(Instruction.Create(OpCodes.Brtrue, faultBlock));
            injectedInstructions.Add(Instruction.Create(OpCodes.Ldloc, trapA));
            injectedInstructions.Add(Instruction.Create(OpCodes.Stloc, trapB));
            injectedInstructions.Add(faultBlock);
            injectedInstructions.Add(Instruction.Create(OpCodes.Throw));
        }

        // Build cloned and diversified switch handler arms for hot opcodes (AUD-016).
        var switchTargetSet = new HashSet<Instruction>(origTargets, ReferenceEqualityComparer.Instance);
        var ehBoundarySet = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        foreach (var eh in body.ExceptionHandlers)
        {
            if (eh.TryStart is not null) ehBoundarySet.Add(eh.TryStart);
            if (eh.TryEnd is not null) ehBoundarySet.Add(eh.TryEnd);
            if (eh.HandlerStart is not null) ehBoundarySet.Add(eh.HandlerStart);
            if (eh.HandlerEnd is not null) ehBoundarySet.Add(eh.HandlerEnd);
            if (eh.FilterStart is not null) ehBoundarySet.Add(eh.FilterStart);
        }

        var cloneSeed = HMACSHA256.HashData(seed, Encoding.ASCII.GetBytes("poly-handler-clone"));
        var cloneAnchors = new Instruction[VmSeed.CloneSlotCount];
        for (var c = 0; c < VmSeed.CloneSlotCount; c++)
        {
            var canonicalIdx = (byte)VmSeed.CloneableOps[c] - 1;
            var origStart = origTargets[canonicalIdx];
            var k1 = BinaryPrimitives.ReadInt32LittleEndian(cloneSeed.AsSpan((c * 3) % (cloneSeed.Length - 4)));
            var k2 = BinaryPrimitives.ReadInt32LittleEndian(cloneSeed.AsSpan((c * 5 + 7) % (cloneSeed.Length - 4)));

            // Diversified live-state prologue (mutates synthetic trapA/trapB from live op/id without net stack change).
            var prologueStart = liveOpLocal is not null
                ? Instruction.Create(OpCodes.Ldloc, liveOpLocal)
                : Instruction.Create(OpCodes.Ldarg_0);
            cloneAnchors[c] = prologueStart;

            injectedInstructions.Add(prologueStart);
            injectedInstructions.Add(Instruction.CreateLdcI4(k1));
            injectedInstructions.Add((c & 1) == 0 ? Instruction.Create(OpCodes.Xor) : Instruction.Create(OpCodes.Add));
            injectedInstructions.Add(Instruction.Create(OpCodes.Ldloc, trapA));
            injectedInstructions.Add((c & 2) == 0 ? Instruction.Create(OpCodes.Add) : Instruction.Create(OpCodes.Xor));
            injectedInstructions.Add(Instruction.CreateLdcI4(k2));
            injectedInstructions.Add(Instruction.Create(OpCodes.Xor));
            injectedInstructions.Add(Instruction.Create(OpCodes.Stloc, (c & 1) == 0 ? trapA : trapB));

            if (TryExtractSimpleSwitchArm(body.Instructions, origStart, switchTargetSet, ehBoundarySet, out var armSlice))
            {
                foreach (var origInstr in armSlice)
                    injectedInstructions.Add(new Instruction(origInstr.OpCode, origInstr.Operand));
            }
            else
            {
                injectedInstructions.Add(Instruction.Create(OpCodes.Br, origStart));
            }
        }

        for (var i = injectedInstructions.Count - 1; i >= 0; i--)
            body.Instructions.Insert(insertIdx, injectedInstructions[i]);

        var totalSlots = VmSeed.TotalSwitchSlotCount;
        if (handlerPerm.Length != totalSlots)
            throw new InvalidOperationException("Virtualization failed: invalid handler permutation length.");

        var permutedTargets = new Instruction[totalSlots];
        for (var k = 0; k < VmSeed.OpCount; k++)
            permutedTargets[handlerPerm[k]] = origTargets[k];
        for (var b = 0; b < VmSeed.BogusSwitchSlotCount; b++)
            permutedTargets[handlerPerm[VmSeed.OpCount + b]] = decoyAnchors[b];
        for (var c = 0; c < VmSeed.CloneSlotCount; c++)
            permutedTargets[handlerPerm[VmSeed.OpCount + VmSeed.BogusSwitchSlotCount + c]] = cloneAnchors[c];

        switchInstr.Operand = permutedTargets;
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    private static bool TryExtractSimpleSwitchArm(
        IList<Instruction> instructions,
        Instruction armStart,
        HashSet<Instruction> switchTargetSet,
        HashSet<Instruction> ehBoundarySet,
        out List<Instruction> slice)
    {
        slice = new List<Instruction>(12);
        var startIdx = instructions.IndexOf(armStart);
        if (startIdx < 0)
            return false;

        const int maxArmLen = 20;
        for (var i = startIdx; i < Math.Min(instructions.Count, startIdx + maxArmLen); i++)
        {
            var instr = instructions[i];
            if (i > startIdx && (switchTargetSet.Contains(instr) || ehBoundarySet.Contains(instr)))
                return false;

            slice.Add(instr);
            var flow = instr.OpCode.FlowControl;
            if (flow == FlowControl.Branch)
            {
                // Clean unconditional break back to loop header (never leave/switch).
                return instr.OpCode.Code is Code.Br or Code.Br_S && instr.Operand is Instruction;
            }

            if (flow is FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw ||
                instr.OpCode.Code is Code.Switch or Code.Leave or Code.Leave_S or Code.Endfinally or Code.Endfilter)
            {
                return false;
            }
        }

        return false;
    }

    internal static TypeDef CopyRuntimeType(
        ModuleDef dest,
        byte[] runtimeAssemblyBytes,
        string originTypeFullName,
        string targetNamespace,
        string targetName)
    {
        ArgumentNullException.ThrowIfNull(dest);
        ArgumentNullException.ThrowIfNull(runtimeAssemblyBytes);
        using var source = ModuleDefMD.Load(runtimeAssemblyBytes);
        var origin = source.Find(originTypeFullName, isReflectionName: false)
            ?? throw new InvalidOperationException(
                $"Embedded runtime assembly does not contain '{originTypeFullName}'.");

        var map = new Dictionary<IDnlibDef, IDnlibDef>();
        var cloned = CloneTypeSkeleton(origin, map);
        cloned.Namespace = targetNamespace;
        cloned.Name = targetName;
        EnsureUniqueName(dest, cloned);
        dest.Types.Add(cloned);

        var importer = new Importer(
            dest,
            ImporterOptions.TryToUseDefs,
            new GenericParamContext(),
            new CopiedMemberMapper(dest, map));

        CopyTypeContents(origin, cloned, importer, map);
        RetargetCorlib(cloned, dest);
        return cloned;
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
        foreach (var ca in origin.CustomAttributes)
        {
            if (ca.TypeFullName == "System.Runtime.InteropServices.UnmanagedFunctionPointerAttribute" &&
                ca.Constructor is not null &&
                importer.Import(ca.Constructor) is ICustomAttributeType importedCtor)
            {
                var clonedCa = new CustomAttribute(importedCtor);
                foreach (var arg in ca.ConstructorArguments)
                    clonedCa.ConstructorArguments.Add(new CAArgument(importer.Import(arg.Type), arg.Value));
                cloned.CustomAttributes.Add(clonedCa);
            }
        }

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
        {
            // Runtime-implemented delegate methods (.ctor, Invoke, BeginInvoke, EndInvoke) carry no CIL body.
            if ((origin.ImplAttributes & MethodImplAttributes.Runtime) != 0)
                return;
            throw new InvalidOperationException(
                $"Virtualization failed: embedded method '{origin.FullName}' has no body.");
        }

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
        PipelineContext context,
        TypeDef vmType,
        ModuleDef dest,
        byte[] code,
        int[] starts,
        byte[] opMap,
        byte[] xorKey,
        IReadOnlyList<IMethod> methods,
        IReadOnlyList<IField> fields,
        IReadOnlyList<bool>? fieldIsStatic,
        IReadOnlyList<ITypeDefOrRef> types,
        IReadOnlyList<ITypeDefOrRef> returnTypes,
        IReadOnlyList<ITypeDefOrRef> argumentTypes,
        IReadOnlyList<int> argumentCounts,
        byte[] localCounts,
        byte[] maxStacks,
        byte opMapMask,
        byte xorKeyMask,
        int idMask,
        bool staticDispatchOnly,
        IReadOnlyList<TypeSig>? returnTypeSigs,
        IReadOnlyList<TypeSig>? argumentTypeSigs,
        IReadOnlyList<byte>? methodCallFlags,
        int[] handlerPerm,
        byte[] strPoolBlob,
        byte[] constPoolBlob,
        byte[]? poolKey,
        byte poolKeyMask,
        int[] ehStarts,
        int[] ehTable,
        IReadOnlyList<int>? localKindCounts,
        IReadOnlyList<byte>? localKinds,
        byte[] effectiveSeed,
        byte[]? cloneEncodedByCanonical,
        bool nativeVm)
    {
        var existing = vmType.FindStaticConstructor();
        if (existing is not null)
            vmType.Methods.Remove(existing);

        var init = vmType.FindMethod("Init")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.Init was not found after import.");
        var initNative = vmType.FindMethod("InitNative")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.InitNative was not found after import.");
        var initPools = vmType.FindMethod("InitPools")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.InitPools was not found after import.");
        var initEh = vmType.FindMethod("InitEh")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.InitEh was not found after import.");
        var initStatic = vmType.FindMethod("InitStatic")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.InitStatic was not found after import.");

        var initArray = new MemberRefUser(
            dest,
            "InitializeArray",
            MethodSig.CreateStatic(
                dest.CorLibTypes.Void,
                new ClassSig(CorlibRef(dest, "System", "Array")),
                new ValueTypeSig(CorlibRef(dest, "System", "RuntimeFieldHandle"))),
            CorlibRef(dest, "System.Runtime.CompilerServices", "RuntimeHelpers"));

        var metadata = BuildStaticDispatchers(
            vmType, dest, methods, fields, fieldIsStatic, types, returnTypes, argumentTypes, staticDispatchOnly,
            returnTypeSigs, argumentTypeSigs, methodCallFlags, effectiveSeed);

        if (staticDispatchOnly)
            StripReflectionFallbacks(vmType);
        else
            BuildResolvers(vmType, dest, methods, fields, types, returnTypes, argumentTypes);

        var effectiveOpMap = new byte[opMap.Length];
        for (var i = 0; i < opMap.Length; i++)
        {
            var canonical = opMap[i];
            if (canonical >= 1 && canonical <= VmSeed.OpCount)
                effectiveOpMap[i] = (byte)(handlerPerm[canonical - 1] + 1);
            else
                effectiveOpMap[i] = canonical;
        }

        if (cloneEncodedByCanonical is { Length: 256 })
        {
            for (var c = 0; c < VmSeed.CloneSlotCount; c++)
            {
                var wire = cloneEncodedByCanonical[(byte)VmSeed.CloneableOps[c]];
                if (wire != 0)
                    effectiveOpMap[wire] = (byte)(handlerPerm[VmSeed.OpCount + VmSeed.BogusSwitchSlotCount + c] + 1);
            }
        }

        var maskedOpMap = new byte[effectiveOpMap.Length];
        for (var i = 0; i < effectiveOpMap.Length; i++)
            maskedOpMap[i] = (byte)(effectiveOpMap[i] ^ (byte)(opMapMask ^ (i * 31)));

        var bridgeUnmask = FindAntiTamperUnmaskMethod(dest);
        var effectiveXorKey = xorKey;
        byte[]? bridgeSecret = null;
        if (bridgeUnmask is not null && context.IntegrityBridgeSecret is { Length: 32 } secret)
        {
            bridgeSecret = secret;
            effectiveXorKey = new byte[xorKey.Length];
            for (var i = 0; i < xorKey.Length; i++)
                effectiveXorKey[i] = (byte)(xorKey[i] ^ bridgeSecret[i % bridgeSecret.Length]);
        }

        var maskedXorKey = new byte[effectiveXorKey.Length];
        for (var i = 0; i < effectiveXorKey.Length; i++)
            maskedXorKey[i] = (byte)(effectiveXorKey[i] ^ (byte)(xorKeyMask ^ (i * 17)));

        var effectivePoolKey = poolKey is { Length: 32 } ? poolKey : new byte[32];
        if (bridgeUnmask is not null && bridgeSecret is not null)
        {
            var bridgePoolKey = new byte[effectivePoolKey.Length];
            for (var i = 0; i < effectivePoolKey.Length; i++)
                bridgePoolKey[i] = (byte)(effectivePoolKey[i] ^ bridgeSecret[i % bridgeSecret.Length]);
            effectivePoolKey = bridgePoolKey;
        }

        var maskedPoolKey = new byte[effectivePoolKey.Length];
        for (var i = 0; i < effectivePoolKey.Length; i++)
            maskedPoolKey[i] = (byte)(effectivePoolKey[i] ^ (byte)(poolKeyMask ^ (i * 29)));

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(dest.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var body = new CilBody();
        cctor.Body = body;

        if (nativeVm)
        {
            // Native-hosted VM: bytecode, opMap, xorKey, starts, and EH clauses live solely inside the
            // encrypted ONV1 overlay in Obfy.NativeHost (never embedded in the managed PE).
            body.Instructions.Add(Instruction.CreateLdcI4(methods.Count));
            body.Instructions.Add(Instruction.CreateLdcI4(fields.Count));
            body.Instructions.Add(Instruction.CreateLdcI4(types.Count));
            EmitIntArray(body, dest, vmType, argumentCounts as int[] ?? argumentCounts.ToArray(), initArray, "rva_argCounts");
            body.Instructions.Add(Instruction.Create(OpCodes.Call, initNative));
        }
        else
        {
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
        }

        var (staticMetaMask, staticMetaIntMask) = VmSeed.CreateStaticMetaMasks(effectiveSeed);
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(metadata.ReturnKinds, staticMetaMask, 0), initArray, "rva_retKinds");
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(metadata.ArgumentKinds, staticMetaMask, 1), initArray, "rva_argKinds");
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(metadata.MethodRetKinds, staticMetaMask, 2), initArray, "rva_mRetKinds");
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(metadata.MethodFlags, staticMetaMask, 3), initArray, "rva_mFlags");
        EmitIntArray(body, dest, vmType, VmSeed.MaskStaticMetaInts(metadata.MethodArgCounts, staticMetaIntMask, 0), initArray, "rva_mArgCounts");
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(metadata.MethodArgKinds, staticMetaMask, 4), initArray, "rva_mArgKinds");
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(metadata.FieldKinds, staticMetaMask, 5), initArray, "rva_fieldKinds");
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(metadata.TypeKinds, staticMetaMask, 6), initArray, "rva_typeKinds");
        var effectiveLocalKindCounts = localKindCounts is not null
            ? (localKindCounts as int[] ?? localKindCounts.ToArray())
            : new int[starts.Length];
        var effectiveLocalKinds = localKinds is not null
            ? (localKinds as byte[] ?? localKinds.ToArray())
            : Array.Empty<byte>();
        EmitIntArray(body, dest, vmType, VmSeed.MaskStaticMetaInts(effectiveLocalKindCounts, staticMetaIntMask, 1), initArray, "rva_localKindCounts");
        EmitByteArray(body, dest, vmType, VmSeed.MaskStaticMetaBytes(effectiveLocalKinds, staticMetaMask, 7), initArray, "rva_localKinds");
        body.Instructions.Add(staticDispatchOnly ? Instruction.Create(OpCodes.Ldc_I4_1) : Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(staticMetaMask));
        body.Instructions.Add(Instruction.CreateLdcI4(staticMetaIntMask));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, initStatic));

        EmitByteArray(body, dest, vmType, strPoolBlob, initArray, "rva_strPool");
        EmitByteArray(body, dest, vmType, constPoolBlob, initArray, "rva_constPool");
        EmitByteArray(body, dest, vmType, maskedPoolKey, initArray, "rva_poolKey");
        body.Instructions.Add(Instruction.CreateLdcI4(poolKeyMask));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, initPools));

        if (!nativeVm)
        {
            EmitIntArray(body, dest, vmType, ehStarts, initArray, "rva_ehStarts");
            EmitIntArray(body, dest, vmType, ehTable, initArray, "rva_ehTable");
            body.Instructions.Add(Instruction.Create(OpCodes.Call, initEh));
        }

        if (bridgeUnmask is not null && bridgeSecret is not null)
        {
            if (!nativeVm)
            {
                var xorKeyField = vmType.FindField("_xorKey")
                    ?? throw new InvalidOperationException(
                        "Virtualization failed: Obfy.Runtime.Vm._xorKey was not found after import.");
                body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, xorKeyField));
                body.Instructions.Add(Instruction.Create(OpCodes.Call, bridgeUnmask));
            }

            var poolKeyField = vmType.FindField("_poolKey")
                ?? throw new InvalidOperationException(
                    "Virtualization failed: Obfy.Runtime.Vm._poolKey was not found after import.");
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, poolKeyField));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, bridgeUnmask));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        vmType.Methods.Add(cctor);
    }

    private static void ReplaceRunWithNativeBridge(TypeDef vmType)
    {
        var run = vmType.FindMethod("Run")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.Run was not found after import.");
        var runNative = vmType.FindMethod("RunNative")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.RunNative was not found after import.");

        var body = new CilBody { MaxStack = 4 };
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, runNative));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        run.Body = body;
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

    private readonly record struct StaticDispatchMetadata(
        byte[] ReturnKinds,
        byte[] ArgumentKinds,
        byte[] MethodRetKinds,
        byte[] MethodFlags,
        int[] MethodArgCounts,
        byte[] MethodArgKinds,
        byte[] FieldKinds,
        byte[] TypeKinds);

    private static readonly string[] ReflectionFallbackMethodNames =
    [
        "CreateFrameFallback",
        "DefaultCellValueForType",
        "DoRetFallback",
        "WriteBackTopArgFallback",
        "NewObjDirectFallback",
        "NewObjReflectionFallback",
        "NewObjReflectionLegacy",
        "NewObjWithResolvedReflectionMethod",
        "CallDirectFallback",
        "CallReflectionFallback",
        "CallReflectionLegacy",
        "CallWithResolvedReflectionMethod",
        "CoerceArgTypeFallback",
        "BoxReflectionFallback",
        "UnboxAnyReflectionFallback",
        "CastObjReflectionFallback",
        "NewarrReflectionFallback",
        "LdelemReflectionFallback",
        "StelemReflectionFallback",
        "LdFldDirectFallback",
        "LdFldReflectionFallback",
        "LdFldReflectionLegacy",
        "StFldDirectFallback",
        "FixNativeUIntArgs",
        "InitNative",
        "InitNativeVm",
        "RunNative",
        "NativeBridgeCallback",
        "DecodeNativeVmKey",
        "InvokeNativeNewobj",
        "InvokeNativeCall",
        "InvokeNativeCallConstrained",
        "StFldReflectionFallback",
        "StFldReflectionLegacy",
        "StFldWithResolvedReflectionField",
        "InitobjReflectionFallback",
        "LdobjReflectionFallback",
        "StobjReflectionFallback",
        "CallConstrainedDirectFallback",
        "CallConstrainedReflectionFallback",
        "PrepareConstrainedReflectionTarget",
        "VmKindFromType",
        "CloneIfStruct",
        "CloneByRefStructArgs",
        "ResolveMethodByIndex",
        "ResolveFieldByIndex",
        "ResolveTypeByIndex",
        "ReadMethod",
        "ReadField",
        "ReadType",
        "ReturnTypeAt",
        "ArgumentTypeAt",
        "PopArgs",
        "PopArgsWithByRef",
        "WriteBackByRefArgTypes",
        "Invoke",
        "FromClr",
        "UnboxArg",
        "ToClr",
        "BoxReturn",
        "CoerceFloatSlotType",
        "CastRef",
        "SameUnderlyingType",
        "UnderlyingOrSelf",
        "MatchesExceptionTypeFallback"
    ];

    private static MethodDef? FindAntiTamperUnmaskMethod(ModuleDef module)
    {
        foreach (var type in module.Types)
        {
            if (type.Namespace?.String != "Obfy.Runtime" || type.Name?.String != "<AntiTamper>")
                continue;

            var unmask = type.FindMethod("UnmaskKey");
            if (unmask is not null &&
                unmask.IsStatic &&
                unmask.MethodSig?.Params.Count == 1 &&
                unmask.MethodSig.Params[0] is SZArraySig { Next.ElementType: ElementType.U1 })
            {
                return unmask;
            }
        }

        return null;
    }

    private static readonly string[] NativeVmBridgeMethodNames =
    [
        "InitNative",
        "InitNativeVm",
        "RunNative",
        "NativeBridgeCallback",
        "DecodeNativeVmKey",
        "FromNativeVal",
        "ToNativeVal",
        "ReadNativeValAt",
        "WriteNativeValAt",
        "InvokeNativeNewobj",
        "InvokeNativeCall",
        "InvokeNativeCallConstrained"
    ];

    private static readonly string[] NativeVmBridgeFieldNames =
    [
        "_nativeExec",
        "_nativeBridgeKeepAlive",
        "_nativeBridgePtr"
    ];

    private static readonly string[] NativeVmBridgeNestedTypeNames =
    [
        "NativeVmExecDelegate",
        "NativeVmBridgeDelegate",
        "NativeVmVal",
        "NativeVmBridgeReq",
        "NativeSession"
    ];

    private static void StripNativeVmBridge(TypeDef vmType)
    {
        foreach (var name in NativeVmBridgeMethodNames)
        {
            var m = vmType.FindMethod(name);
            if (m is not null)
                vmType.Methods.Remove(m);
        }

        foreach (var name in NativeVmBridgeFieldNames)
        {
            var f = vmType.FindField(name);
            if (f is not null)
                vmType.Fields.Remove(f);
        }

        for (var i = vmType.NestedTypes.Count - 1; i >= 0; i--)
        {
            var n = vmType.NestedTypes[i].Name?.String;
            if (n is not null && (Array.IndexOf(NativeVmBridgeNestedTypeNames, n) >= 0 || n == "<>O"))
                vmType.NestedTypes.RemoveAt(i);
        }
    }

    private static void StripReflectionFallbacks(TypeDef vmType)
    {
        var fault = vmType.FindMethod("Fault")
            ?? throw new InvalidOperationException(
                "Virtualization failed: Obfy.Runtime.Vm.Fault was not found after import.");

        foreach (var name in ReflectionFallbackMethodNames)
        {
            var method = vmType.FindMethod(name);
            if (method is null || method.Body is null)
                continue;

            var body = new CilBody { InitLocals = false, MaxStack = 1 };
            body.Instructions.Add(Instruction.Create(OpCodes.Call, fault));
            body.Instructions.Add(Instruction.Create(OpCodes.Throw));
            body.UpdateInstructionOffsets();
            method.ImplAttributes = MethodImplAttributes.IL;
            method.Body = body;
        }
    }

    private static StaticDispatchMetadata BuildStaticDispatchers(
        TypeDef vmType,
        ModuleDef dest,
        IReadOnlyList<IMethod> methods,
        IReadOnlyList<IField> fields,
        IReadOnlyList<bool>? fieldIsStatic,
        IReadOnlyList<ITypeDefOrRef> types,
        IReadOnlyList<ITypeDefOrRef> returnTypes,
        IReadOnlyList<ITypeDefOrRef> argumentTypes,
        bool staticDispatchOnly,
        IReadOnlyList<TypeSig>? returnTypeSigs,
        IReadOnlyList<TypeSig>? argumentTypeSigs,
        IReadOnlyList<byte>? methodCallFlags,
        byte[] seed)
    {
        var packR4 = vmType.FindMethod("PackR4")
            ?? throw new InvalidOperationException("Virtualization failed: Obfy.Runtime.Vm.PackR4 missing.");
        var packR8 = vmType.FindMethod("PackR8")
            ?? throw new InvalidOperationException("Virtualization failed: Obfy.Runtime.Vm.PackR8 missing.");
        var unpackR4 = vmType.FindMethod("UnpackR4")
            ?? throw new InvalidOperationException("Virtualization failed: Obfy.Runtime.Vm.UnpackR4 missing.");
        var unpackR8 = vmType.FindMethod("UnpackR8")
            ?? throw new InvalidOperationException("Virtualization failed: Obfy.Runtime.Vm.UnpackR8 missing.");

        var returnKinds = new byte[returnTypes.Count];
        for (var i = 0; i < returnTypes.Count; i++)
        {
            var classified = returnTypeSigs is not null
                ? VmStaticDispatchRules.TryClassifyTypeSig(returnTypeSigs[i], dest, out var kind, out _, out _)
                : VmStaticDispatchRules.TryClassifyTypeDefOrRef(returnTypes[i], dest, out kind, out _, out _);
            returnKinds[i] = classified ? kind : VmStaticDispatchRules.VmKindUnknown;
        }

        var argumentKinds = new byte[argumentTypes.Count];
        for (var i = 0; i < argumentTypes.Count; i++)
        {
            var classified = argumentTypeSigs is not null
                ? VmStaticDispatchRules.TryClassifyTypeSig(argumentTypeSigs[i], dest, out var kind, out _, out _)
                : VmStaticDispatchRules.TryClassifyTypeDefOrRef(argumentTypes[i], dest, out kind, out _, out _);
            argumentKinds[i] = classified ? kind : VmStaticDispatchRules.VmKindUnknown;
        }

        var objectSig = dest.CorLibTypes.Object;
        var objectArraySig = new SZArraySig(objectSig);
        var byRefObjectSig = new ByRefSig(objectSig);
        var arraySig = new ClassSig(CorlibRef(dest, "System", "Array"));
        var byRefArraySig = new ByRefSig(arraySig);

        var methodRetKinds = new byte[methods.Count];
        var methodFlags = new byte[methods.Count];
        var methodArgCounts = new int[methods.Count];
        var methodArgKindsList = new List<byte>();
        var invokeHelpers = new MethodDef?[methods.Count];
        var newobjHelpers = new MethodDef?[methods.Count];

        for (var i = 0; i < methods.Count; i++)
        {
            var method = methods[i];
            var sig = method.MethodSig;
            var hasThis = sig?.HasThis == true;
            var callFlags = methodCallFlags is not null ? methodCallFlags[i] : (byte)0;
            var seenCallOrVirt = callFlags == 0 || (callFlags & (VmMemberTables.CallFlag | VmMemberTables.CallvirtFlag)) != 0;
            var seenNewobj = callFlags == 0 || (callFlags & VmMemberTables.NewobjFlag) != 0;
            var canCall = seenCallOrVirt && VmStaticDispatchRules.CanStaticDispatchMethod(method, isNewobj: false, dest);
            var canNewobj = seenNewobj && VmStaticDispatchRules.CanStaticDispatchMethod(method, isNewobj: true, dest);

            var declKind = VmStaticDispatchRules.VmKindRef;
            if (method.DeclaringType is { } dt &&
                VmStaticDispatchRules.TryClassifyTypeDefOrRef(dt, dest, out var dk, out _, out _))
            {
                declKind = dk;
            }

            var retKind = VmStaticDispatchRules.VmKindVoid;
            if ((canCall || canNewobj) && sig is not null)
            {
                var retSig = VmStaticDispatchRules.ResolveMemberTypeSig(sig.RetType, method);
                if (retSig is not null && VmStaticDispatchRules.TryClassifyTypeSig(retSig, dest, out var rk, out _, out _))
                    retKind = rk;

                var argc = sig.Params.Count;
                methodArgCounts[i] = argc;
                for (var p = 0; p < argc; p++)
                {
                    var pSig = VmStaticDispatchRules.ResolveMemberTypeSig(sig.Params[p], method);
                    var pk = pSig is not null && VmStaticDispatchRules.TryClassifyTypeSig(pSig, dest, out var k, out _, out _)
                        ? k
                        : VmStaticDispatchRules.VmKindRef;
                    methodArgKindsList.Add(pk);
                }

                if (canCall)
                    invokeHelpers[i] = EmitInvokeHelper(vmType, dest, method, i, objectArraySig, byRefObjectSig, staticDispatchOnly, callFlags);
                if (canNewobj)
                    newobjHelpers[i] = EmitNewobjHelper(vmType, dest, method, i, objectArraySig, byRefObjectSig);
            }
            else if (sig is not null)
            {
                methodArgCounts[i] = sig.Params.Count;
                for (var p = 0; p < sig.Params.Count; p++)
                    methodArgKindsList.Add(VmStaticDispatchRules.VmKindRef);
            }

            methodRetKinds[i] = retKind;
            methodFlags[i] = (byte)(
                (hasThis ? 0x01 : 0x00) |
                (canCall ? 0x02 : 0x00) |
                (canNewobj ? 0x04 : 0x00) |
                ((declKind & 0x0F) << 4));
        }

        var fieldKinds = new byte[fields.Count];
        var readFieldHelpers = new MethodDef?[fields.Count];
        var writeFieldHelpers = new MethodDef?[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            var resolved = field as FieldDef ?? field.ResolveFieldDef();
            bool hasKnownStatic;
            bool isStatic;
            if (fieldIsStatic is not null)
            {
                isStatic = fieldIsStatic[i];
                hasKnownStatic = true;
            }
            else if (resolved is not null)
            {
                isStatic = resolved.IsStatic;
                hasKnownStatic = true;
            }
            else
            {
                isStatic = false;
                hasKnownStatic = false;
            }

            var canRead = hasKnownStatic && VmStaticDispatchRules.CanStaticDispatchField(field, forWrite: false, dest);
            var canWrite = hasKnownStatic && VmStaticDispatchRules.CanStaticDispatchField(field, forWrite: true, dest);
            var fKind = VmStaticDispatchRules.VmKindRef;
            if (canRead || canWrite)
            {
                var fSig = VmStaticDispatchRules.ResolveMemberTypeSig(field.FieldSig?.Type, field.DeclaringType);
                if (fSig is not null && VmStaticDispatchRules.TryClassifyTypeSig(fSig, dest, out var fk, out _, out _))
                    fKind = fk;
            }

            if (canRead)
                readFieldHelpers[i] = EmitReadFieldHelper(vmType, dest, field, isStatic, i, objectSig, byRefObjectSig, staticDispatchOnly);
            if (canWrite)
                writeFieldHelpers[i] = EmitWriteFieldHelper(vmType, dest, field, isStatic, i, objectSig, byRefObjectSig, staticDispatchOnly);

            fieldKinds[i] = (byte)(((canRead || canWrite) ? 0x80 : 0x00) | (isStatic ? 0x40 : 0x00) | (fKind & 0x0F));
        }

        var typeKinds = new byte[types.Count];
        var initobjHelpers = new MethodDef?[types.Count];
        var newarrHelpers = new MethodDef?[types.Count];
        var isinstHelpers = new MethodDef?[types.Count];
        var castclassHelpers = new MethodDef?[types.Count];
        var boxHelpers = new MethodDef?[types.Count];
        var unboxAnyHelpers = new MethodDef?[types.Count];
        for (var i = 0; i < types.Count; i++)
        {
            var type = types[i];
            var isAccessible = VmStaticDispatchRules.IsAccessibleType(type, dest);
            var classified = VmStaticDispatchRules.TryClassifyTypeDefOrRef(type, dest, out var kind, out var isValueType, out _);
            var canBoxUnbox = isAccessible && classified;

            typeKinds[i] = (byte)(
                (isAccessible ? 0x80 : 0x00) |
                (classified && isValueType ? 0x40 : 0x00) |
                (canBoxUnbox ? 0x20 : 0x00) |
                (kind & 0x0F));

            if (isAccessible)
            {
                if (!string.Equals(type.FullName, "System.Void", StringComparison.Ordinal))
                    newarrHelpers[i] = EmitNewarrHelper(vmType, dest, type, i, byRefArraySig);
                isinstHelpers[i] = EmitTypeTestHelper(vmType, dest, type, "<di_" + i + ">", isCast: false, objectSig, byRefObjectSig);
                castclassHelpers[i] = EmitTypeTestHelper(vmType, dest, type, "<dk_" + i + ">", isCast: true, objectSig, byRefObjectSig);

                if (canBoxUnbox)
                {
                    if (isValueType)
                    {
                        boxHelpers[i] = EmitBoxHelper(vmType, dest, type, kind, i, objectSig, byRefObjectSig, unpackR4, unpackR8);
                        if (kind == VmStaticDispatchRules.VmKindStruct)
                            initobjHelpers[i] = EmitInitobjHelper(vmType, dest, type, i, byRefObjectSig);
                    }

                    unboxAnyHelpers[i] = EmitUnboxAnyHelper(vmType, dest, type, kind, isValueType, i, objectSig, byRefObjectSig, packR4, packR8);
                }
            }
        }

        BuildStaticSwitch(vmType, "TryInvokeDirect", invokeHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, GetParam(vmType, "TryInvokeDirect", 4)));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (stub, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, stub.Parameters[4]));
        });

        BuildStaticSwitch(vmType, "TryNewobjDirect", newobjHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (_, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        });

        BuildStaticSwitch(vmType, "TryReadFieldDirect", readFieldHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (_, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        });

        BuildStaticSwitch(vmType, "TryWriteFieldDirect", writeFieldHelpers, seed, outParamZeroInit: null, forwardArgs: (_, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        });

        BuildStaticSwitch(vmType, "TryInitobjDirect", initobjHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (_, body) => body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1)));

        BuildStaticSwitch(vmType, "TryNewarrDirect", newarrHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (_, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        });

        BuildStaticSwitch(vmType, "TryIsinstDirect", isinstHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (_, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        });

        BuildStaticSwitch(vmType, "TryCastclassDirect", castclassHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (_, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        });

        BuildStaticSwitch(vmType, "TryBoxDirect", boxHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
        }, forwardArgs: (_, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
        });

        BuildStaticSwitch(vmType, "TryUnboxAnyDirect", unboxAnyHelpers, seed, outParamZeroInit: body =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_I8));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, GetParam(vmType, "TryUnboxAnyDirect", 4)));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stind_I1));
        }, forwardArgs: (stub, body) =>
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, stub.Parameters[4]));
        });

        return new StaticDispatchMetadata(
            returnKinds,
            argumentKinds,
            methodRetKinds,
            methodFlags,
            methodArgCounts,
            methodArgKindsList.ToArray(),
            fieldKinds,
            typeKinds);
    }

    private static Parameter GetParam(TypeDef vmType, string methodName, int index)
    {
        var method = vmType.FindMethod(methodName)
            ?? throw new InvalidOperationException($"Virtualization failed: Obfy.Runtime.Vm.{methodName} was not found after import.");
        return method.Parameters[index];
    }

    private static MethodDef AddParameterizedHelper(
        TypeDef vmType,
        string name,
        MethodSig sig,
        ushort maxStack,
        Action<CilBody> emit)
    {
        var helper = new MethodDefUser(
            name,
            sig,
            MethodImplAttributes.IL | MethodImplAttributes.NoInlining,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);
        var body = new CilBody { MaxStack = maxStack };
        emit(body);
        body.UpdateInstructionOffsets();
        helper.Body = body;
        vmType.Methods.Add(helper);
        return helper;
    }

    private static void BuildStaticSwitch(
        TypeDef vmType,
        string name,
        MethodDef?[] helpers,
        byte[] seed,
        Action<CilBody>? outParamZeroInit,
        Action<MethodDef, CilBody> forwardArgs)
    {
        var stub = vmType.FindMethod(name)
            ?? throw new InvalidOperationException(
                $"Virtualization failed: Obfy.Runtime.Vm.{name} was not found after import.");

        var any = false;
        foreach (var h in helpers)
        {
            if (h is not null)
            {
                any = true;
                break;
            }
        }

        if (!any)
            return;

        var body = new CilBody { MaxStack = 8 };
        outParamZeroInit?.Invoke(body);

        var fallback = Instruction.Create(OpCodes.Ldc_I4_0);
        var caseAnchors = new List<(Instruction Start, MethodDef Helper)>();

        // AUD-016: Scramble static dispatch switch tables using a per-build bijective power-of-2
        // affine+XOR index map and shuffled physical case emission order.
        var tableHash = HMACSHA256.HashData(seed, Encoding.UTF8.GetBytes("static-switch:" + name));
        var useScrambled = helpers.Length <= 2048;
        Instruction[] cases;
        if (useScrambled)
        {
            var tableLen = 4;
            while (tableLen < helpers.Length + 2)
                tableLen <<= 1;
            var mask = tableLen - 1;
            var xorMask = BinaryPrimitives.ReadInt32LittleEndian(tableHash.AsSpan(0, 4)) & mask;
            var oddMult = (BinaryPrimitives.ReadInt32LittleEndian(tableHash.AsSpan(4, 4)) | 1) & 0x7FFFFFFF;
            var addOff = BinaryPrimitives.ReadInt32LittleEndian(tableHash.AsSpan(8, 4)) & mask;

            cases = new Instruction[tableLen];
            Array.Fill(cases, fallback);
            for (var i = 0; i < helpers.Length; i++)
            {
                var helper = helpers[i];
                if (helper is null)
                    continue;
                var slot = unchecked(((i ^ xorMask) * oddMult) + addOff) & mask;
                var start = Instruction.Create(OpCodes.Nop);
                cases[slot] = start;
                caseAnchors.Add((start, helper));
            }

            // Bounds check before scrambling so out-of-range / negative indices never alias a valid slot.
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.CreateLdcI4(helpers.Length));
            body.Instructions.Add(Instruction.Create(OpCodes.Bge_Un, fallback));

            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.CreateLdcI4(xorMask));
            body.Instructions.Add(Instruction.Create(OpCodes.Xor));
            body.Instructions.Add(Instruction.CreateLdcI4(oddMult));
            body.Instructions.Add(Instruction.Create(OpCodes.Mul));
            body.Instructions.Add(Instruction.CreateLdcI4(addOff));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.CreateLdcI4(mask));
            body.Instructions.Add(Instruction.Create(OpCodes.And));
            body.Instructions.Add(Instruction.Create(OpCodes.Switch, cases));
        }
        else
        {
            cases = new Instruction[helpers.Length];
            for (var i = 0; i < helpers.Length; i++)
            {
                var helper = helpers[i];
                if (helper is null)
                {
                    cases[i] = fallback;
                }
                else
                {
                    var start = Instruction.Create(OpCodes.Nop);
                    cases[i] = start;
                    caseAnchors.Add((start, helper));
                }
            }

            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Switch, cases));
        }

        body.Instructions.Add(fallback);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // Shuffle physical case-block emission order deterministically from seed + table name.
        var rng = new Random(BinaryPrimitives.ReadInt32LittleEndian(tableHash.AsSpan(12, 4)));
        for (var i = caseAnchors.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (caseAnchors[i], caseAnchors[j]) = (caseAnchors[j], caseAnchors[i]);
        }

        foreach (var (start, helper) in caseAnchors)
        {
            body.Instructions.Add(start);
            forwardArgs(stub, body);
            body.Instructions.Add(Instruction.Create(OpCodes.Call, helper));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }

        body.SimplifyBranches();
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
        stub.Body = body;
    }

    private static MethodDef EmitInvokeHelper(
        TypeDef vmType,
        ModuleDef dest,
        IMethod method,
        int index,
        SZArraySig objectArraySig,
        ByRefSig byRefObjectSig,
        bool staticDispatchOnly,
        byte callFlags)
    {
        var sig = method.MethodSig!;
        var resolvedRet = VmStaticDispatchRules.ResolveMemberTypeSig(sig.RetType, method)!;
        var isVoid = resolvedRet.ElementType == ElementType.Void;
        var maxStack = (ushort)Math.Max(12, sig.Params.Count + 8);

        return AddParameterizedHelper(
            vmType,
            "<dm_" + index + ">",
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, byRefObjectSig, objectArraySig, dest.CorLibTypes.Boolean, byRefObjectSig),
            maxStack,
            body =>
            {
                body.InitLocals = true;
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));

                var hasThis = sig.HasThis;
                var declType = method.DeclaringType!;
                var declIsValueType = IsTypeDefOrRefValueType(declType, dest);
                var baseMethod = method is MethodSpec ms ? ms.Method : method;
                var resolvedMethod = baseMethod as MethodDef ?? baseMethod?.ResolveMethodDef();
                var declTypeDef = UnwrapTypeDef(declType);
                var isCtor = resolvedMethod?.IsConstructor == true || method.Name == ".ctor";

                if (hasThis && !staticDispatchOnly)
                {
                    var okTarget = Instruction.Create(OpCodes.Nop);
                    if (declIsValueType && (isCtor || VmStaticDispatchRules.IsNullableTypeDefOrRef(declType)))
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, okTarget));
                    }

                    if (VmStaticDispatchRules.IsUIntPtrTypeDefOrRef(declType))
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Isinst, dest.CorLibTypes.IntPtr.ToTypeDefOrRef()));
                        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, okTarget));
                    }

                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                    body.Instructions.Add(Instruction.Create(OpCodes.Isinst, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, okTarget));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                    body.Instructions.Add(okTarget);
                }

                EmitByRefParamLocals(
                    body, method, sig, argsArgIndex: 1,
                    out var paramSigs, out var byRefLocals, out var byRefElemSigs, out var hasByRefLocals);

                Local? structLocal = null;
                if (hasThis && declIsValueType)
                {
                    structLocal = new Local(GetValueTypeSig(declType));
                    body.Variables.Add(structLocal);
                    if (isCtor)
                    {
                        var haveTarget = Instruction.Create(OpCodes.Nop);
                        var readyTarget = Instruction.Create(OpCodes.Nop);
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, haveTarget));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, structLocal));
                        body.Instructions.Add(Instruction.Create(OpCodes.Initobj, declType));
                        body.Instructions.Add(Instruction.Create(OpCodes.Br, readyTarget));
                        body.Instructions.Add(haveTarget);
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, declType));
                        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, structLocal));
                        body.Instructions.Add(readyTarget);
                    }
                    else if (VmStaticDispatchRules.IsUIntPtrTypeDefOrRef(declType))
                    {
                        var fromUIntPtr = Instruction.Create(OpCodes.Nop);
                        var doneUnbox = Instruction.Create(OpCodes.Nop);
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Isinst, declType));
                        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, fromUIntPtr));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, dest.CorLibTypes.IntPtr.ToTypeDefOrRef()));
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
                        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, structLocal));
                        body.Instructions.Add(Instruction.Create(OpCodes.Br, doneUnbox));
                        body.Instructions.Add(fromUIntPtr);
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, declType));
                        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, structLocal));
                        body.Instructions.Add(doneUnbox);
                    }
                    else
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, declType));
                        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, structLocal));
                    }
                }

                var needsFinally = structLocal is not null || hasByRefLocals;
                Local? retLocal = null;
                Instruction? tryStart = null;
                if (needsFinally)
                {
                    if (!isVoid)
                    {
                        retLocal = new Local(dest.CorLibTypes.Object);
                        body.Variables.Add(retLocal);
                    }

                    tryStart = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(tryStart);
                }
                else if (!isVoid)
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
                }

                if (hasThis)
                {
                    if (structLocal is not null)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, structLocal));
                    }
                    else
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Castclass, declType));
                    }
                }

                for (var p = 0; p < sig.Params.Count; p++)
                {
                    if (byRefLocals[p] is { } byRefLocal)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, byRefLocal));
                    }
                    else
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                        body.Instructions.Add(Instruction.CreateLdcI4(p));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                        EmitCastOrUnbox(body, paramSigs[p]);
                    }
                }

                if (!hasThis)
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Call, method));
                }
                else
                {
                    var mustCallVirt = declTypeDef?.IsInterface == true || resolvedMethod?.IsAbstract == true;
                    var canAlwaysCallDirect = resolvedMethod is not null && !resolvedMethod.IsVirtual;
                    var hasCall = (callFlags & VmMemberTables.CallFlag) != 0;
                    var hasCallvirt = (callFlags & VmMemberTables.CallvirtFlag) != 0;

                    if (mustCallVirt || (hasCallvirt && !hasCall))
                    {
                        if (declIsValueType)
                            body.Instructions.Add(Instruction.Create(OpCodes.Constrained, declType));
                        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, method));
                    }
                    else if (hasCall && !hasCallvirt)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Call, method));
                    }
                    else if (!hasCall && !hasCallvirt && canAlwaysCallDirect)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Call, method));
                    }
                    else
                    {
                        var virtBranch = declIsValueType
                            ? Instruction.Create(OpCodes.Constrained, declType)
                            : Instruction.Create(OpCodes.Callvirt, method);
                        var afterCall = Instruction.Create(OpCodes.Nop);
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, virtBranch));
                        body.Instructions.Add(Instruction.Create(OpCodes.Call, method));
                        body.Instructions.Add(Instruction.Create(OpCodes.Br, afterCall));
                        body.Instructions.Add(virtBranch);
                        if (declIsValueType)
                            body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, method));
                        body.Instructions.Add(afterCall);
                    }
                }

                if (needsFinally)
                {
                    if (!isVoid)
                    {
                        if (resolvedRet.IsValueType)
                            body.Instructions.Add(Instruction.Create(OpCodes.Box, resolvedRet.ToTypeDefOrRef()));
                        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLocal!));
                    }

                    var exitAnchor = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(Instruction.Create(OpCodes.Leave, exitAnchor));

                    var finallyStart = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(finallyStart);

                    EmitByRefWriteBack(body, argsArgIndex: 1, byRefLocals, byRefElemSigs);

                    if (structLocal is not null)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, structLocal));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, declType));
                        body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                    }

                    body.Instructions.Add(Instruction.Create(OpCodes.Endfinally));
                    body.Instructions.Add(exitAnchor);

                    if (!isVoid)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, retLocal!));
                        body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                    }

                    body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
                    {
                        TryStart = tryStart!,
                        TryEnd = finallyStart,
                        HandlerStart = finallyStart,
                        HandlerEnd = exitAnchor
                    });
                }
                else if (!isVoid)
                {
                    if (resolvedRet.IsValueType)
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, resolvedRet.ToTypeDefOrRef()));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                }

                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });
    }

    private static MethodDef EmitNewobjHelper(
        TypeDef vmType,
        ModuleDef dest,
        IMethod ctor,
        int index,
        SZArraySig objectArraySig,
        ByRefSig byRefObjectSig)
    {
        var sig = ctor.MethodSig!;
        var maxStack = (ushort)Math.Max(12, sig.Params.Count + 6);
        var declIsValueType = ctor.DeclaringType is { } dt && IsTypeDefOrRefValueType(dt, dest);

        return AddParameterizedHelper(
            vmType,
            "<dc_" + index + ">",
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, objectArraySig, byRefObjectSig),
            maxStack,
            body =>
            {
                body.InitLocals = true;
                EmitByRefParamLocals(
                    body, ctor, sig, argsArgIndex: 0,
                    out var paramSigs, out var byRefLocals, out var byRefElemSigs, out var hasByRefLocals);

                if (hasByRefLocals)
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));

                    var retLocal = new Local(dest.CorLibTypes.Object);
                    body.Variables.Add(retLocal);

                    var tryStart = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(tryStart);

                    for (var p = 0; p < sig.Params.Count; p++)
                    {
                        if (byRefLocals[p] is { } byRefLocal)
                        {
                            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, byRefLocal));
                        }
                        else
                        {
                            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                            body.Instructions.Add(Instruction.CreateLdcI4(p));
                            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                            EmitCastOrUnbox(body, paramSigs[p]);
                        }
                    }

                    body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
                    if (declIsValueType)
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, ctor.DeclaringType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLocal));

                    var exitAnchor = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(Instruction.Create(OpCodes.Leave, exitAnchor));

                    var finallyStart = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(finallyStart);

                    EmitByRefWriteBack(body, argsArgIndex: 0, byRefLocals, byRefElemSigs);

                    body.Instructions.Add(Instruction.Create(OpCodes.Endfinally));
                    body.Instructions.Add(exitAnchor);

                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, retLocal));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));

                    body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
                    {
                        TryStart = tryStart,
                        TryEnd = finallyStart,
                        HandlerStart = finallyStart,
                        HandlerEnd = exitAnchor
                    });
                }
                else
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                    for (var p = 0; p < sig.Params.Count; p++)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.CreateLdcI4(p));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                        EmitCastOrUnbox(body, paramSigs[p]);
                    }

                    body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
                    if (declIsValueType)
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, ctor.DeclaringType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                }

                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });
    }

    private static void EmitByRefParamLocals(
        CilBody body,
        IMethod method,
        MethodSig sig,
        int argsArgIndex,
        out TypeSig[] paramSigs,
        out Local?[] byRefLocals,
        out TypeSig?[] byRefElemSigs,
        out bool hasByRefLocals)
    {
        paramSigs = new TypeSig[sig.Params.Count];
        byRefLocals = new Local?[sig.Params.Count];
        byRefElemSigs = new TypeSig?[sig.Params.Count];
        hasByRefLocals = false;
        for (var p = 0; p < sig.Params.Count; p++)
        {
            var paramSig = VmStaticDispatchRules.ResolveMemberTypeSig(sig.Params[p], method)!;
            paramSigs[p] = paramSig;
            if (paramSig is ByRefSig byRefSig)
            {
                hasByRefLocals = true;
                var elemSig = byRefSig.Next.RemovePinnedAndModifiers() ?? byRefSig.Next;
                var byRefLocal = new Local(elemSig);
                body.Variables.Add(byRefLocal);
                byRefLocals[p] = byRefLocal;
                byRefElemSigs[p] = elemSig;

                var skipInit = Instruction.Create(OpCodes.Nop);
                body.Instructions.Add(CreateLdarg(argsArgIndex));
                body.Instructions.Add(Instruction.CreateLdcI4(p));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, skipInit));
                body.Instructions.Add(CreateLdarg(argsArgIndex));
                body.Instructions.Add(Instruction.CreateLdcI4(p));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
                EmitCastOrUnbox(body, elemSig);
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, byRefLocal));
                body.Instructions.Add(skipInit);
            }
        }
    }

    private static void EmitByRefWriteBack(
        CilBody body,
        int argsArgIndex,
        Local?[] byRefLocals,
        TypeSig?[] byRefElemSigs)
    {
        for (var p = 0; p < byRefLocals.Length; p++)
        {
            if (byRefLocals[p] is not { } byRefLocal)
                continue;

            body.Instructions.Add(CreateLdarg(argsArgIndex));
            body.Instructions.Add(Instruction.CreateLdcI4(p));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, byRefLocal));
            if (byRefElemSigs[p]!.IsValueType)
                body.Instructions.Add(Instruction.Create(OpCodes.Box, byRefElemSigs[p]!.ToTypeDefOrRef()));
            body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }
    }

    private static Instruction CreateLdarg(int argIndex) => argIndex switch
    {
        0 => Instruction.Create(OpCodes.Ldarg_0),
        1 => Instruction.Create(OpCodes.Ldarg_1),
        2 => Instruction.Create(OpCodes.Ldarg_2),
        3 => Instruction.Create(OpCodes.Ldarg_3),
        _ => throw new ArgumentOutOfRangeException(nameof(argIndex))
    };

    private static MethodDef EmitReadFieldHelper(
        TypeDef vmType,
        ModuleDef dest,
        IField field,
        bool isStatic,
        int index,
        CorLibTypeSig objectSig,
        ByRefSig byRefObjectSig,
        bool staticDispatchOnly)
    {
        var declType = field.DeclaringType!;
        var fieldSig = VmStaticDispatchRules.ResolveMemberTypeSig(field.FieldSig!.Type, declType)!;
        var declIsValueType = IsTypeDefOrRefValueType(declType, dest);

        return AddParameterizedHelper(
            vmType,
            "<dfr_" + index + ">",
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, objectSig, byRefObjectSig),
            4,
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));

                if (!isStatic && !staticDispatchOnly)
                {
                    var okTarget = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Isinst, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, okTarget));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                    body.Instructions.Add(okTarget);
                }

                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                if (isStatic)
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, field));
                }
                else
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(declIsValueType
                        ? Instruction.Create(OpCodes.Unbox, declType)
                        : Instruction.Create(OpCodes.Castclass, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldfld, field));
                }

                if (fieldSig.IsValueType)
                    body.Instructions.Add(Instruction.Create(OpCodes.Box, fieldSig.ToTypeDefOrRef()));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });
    }

    private static MethodDef EmitWriteFieldHelper(
        TypeDef vmType,
        ModuleDef dest,
        IField field,
        bool isStatic,
        int index,
        CorLibTypeSig objectSig,
        ByRefSig byRefObjectSig,
        bool staticDispatchOnly)
    {
        var declType = field.DeclaringType!;
        var fieldSig = VmStaticDispatchRules.ResolveMemberTypeSig(field.FieldSig!.Type, declType)!;
        var declIsValueType = IsTypeDefOrRefValueType(declType, dest);

        return AddParameterizedHelper(
            vmType,
            "<dfw_" + index + ">",
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, byRefObjectSig, objectSig),
            6,
            body =>
            {
                body.InitLocals = true;
                if (!isStatic && !staticDispatchOnly)
                {
                    var okTarget = Instruction.Create(OpCodes.Nop);
                    if (declIsValueType)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, okTarget));
                    }

                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                    body.Instructions.Add(Instruction.Create(OpCodes.Isinst, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, okTarget));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                    body.Instructions.Add(okTarget);
                }

                if (isStatic)
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                    EmitCastOrUnbox(body, fieldSig);
                    body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, field));
                }
                else if (declIsValueType)
                {
                    var structLocal = new Local(GetValueTypeSig(declType));
                    body.Variables.Add(structLocal);
                    var haveTarget = Instruction.Create(OpCodes.Nop);
                    var readyTarget = Instruction.Create(OpCodes.Nop);
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                    body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, haveTarget));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, structLocal));
                    body.Instructions.Add(Instruction.Create(OpCodes.Initobj, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Br, readyTarget));
                    body.Instructions.Add(haveTarget);
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                    body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stloc, structLocal));
                    body.Instructions.Add(readyTarget);
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, structLocal));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                    EmitCastOrUnbox(body, fieldSig);
                    body.Instructions.Add(Instruction.Create(OpCodes.Stfld, field));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, structLocal));
                    body.Instructions.Add(Instruction.Create(OpCodes.Box, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                }
                else
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldind_Ref));
                    body.Instructions.Add(Instruction.Create(OpCodes.Castclass, declType));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                    EmitCastOrUnbox(body, fieldSig);
                    body.Instructions.Add(Instruction.Create(OpCodes.Stfld, field));
                }

                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });
    }

    private static MethodDef EmitInitobjHelper(
        TypeDef vmType,
        ModuleDef dest,
        ITypeDefOrRef type,
        int index,
        ByRefSig byRefObjectSig) =>
        AddParameterizedHelper(
            vmType,
            "<dinit_" + index + ">",
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, byRefObjectSig),
            4,
            body =>
            {
                body.InitLocals = true;
                var tmpLocal = new Local(GetValueTypeSig(type));
                body.Variables.Add(tmpLocal);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, tmpLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Initobj, type));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tmpLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });

    private static TypeSig GetValueTypeSig(ITypeDefOrRef type)
    {
        if (type is TypeSpec ts && ts.TypeSig is { } sig)
            return sig.RemovePinnedAndModifiers() ?? new ValueTypeSig(type);
        return new ValueTypeSig(type);
    }

    private static MethodDef EmitNewarrHelper(
        TypeDef vmType,
        ModuleDef dest,
        ITypeDefOrRef elementType,
        int index,
        ByRefSig byRefArraySig) =>
        AddParameterizedHelper(
            vmType,
            "<da_" + index + ">",
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, dest.CorLibTypes.Int32, byRefArraySig),
            4,
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Newarr, elementType));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });

    private static MethodDef EmitTypeTestHelper(
        TypeDef vmType,
        ModuleDef dest,
        ITypeDefOrRef type,
        string name,
        bool isCast,
        CorLibTypeSig objectSig,
        ByRefSig byRefObjectSig) =>
        AddParameterizedHelper(
            vmType,
            name,
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, objectSig, byRefObjectSig),
            4,
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(isCast ? OpCodes.Castclass : OpCodes.Isinst, type));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });

    private static MethodDef EmitBoxHelper(
        TypeDef vmType,
        ModuleDef dest,
        ITypeDefOrRef type,
        byte kind,
        int index,
        CorLibTypeSig objectSig,
        ByRefSig byRefObjectSig,
        MethodDef unpackR4,
        MethodDef unpackR8) =>
        AddParameterizedHelper(
            vmType,
            "<db_" + index + ">",
            MethodSig.CreateStatic(dest.CorLibTypes.Boolean, dest.CorLibTypes.Int64, objectSig, byRefObjectSig),
            4,
            body =>
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                switch (kind)
                {
                    case VmStaticDispatchRules.VmKindBool:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Cgt_Un));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindChar:
                    case VmStaticDispatchRules.VmKindU2:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U2));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindI1:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I1));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindU1:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindI2:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I2));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindI4:
                    case VmStaticDispatchRules.VmKindU4:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindI8:
                    case VmStaticDispatchRules.VmKindU8:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindNativeInt:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(VmStaticDispatchRules.IsUIntPtrTypeDefOrRef(type)
                            ? Instruction.Create(OpCodes.Conv_U)
                            : Instruction.Create(OpCodes.Conv_I));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindR4:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Call, unpackR4));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    case VmStaticDispatchRules.VmKindR8:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                        body.Instructions.Add(Instruction.Create(OpCodes.Call, unpackR8));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                    default:
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                        body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, type));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                        break;
                }

                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });

    private static MethodDef EmitUnboxAnyHelper(
        TypeDef vmType,
        ModuleDef dest,
        ITypeDefOrRef type,
        byte kind,
        bool isValueType,
        int index,
        CorLibTypeSig objectSig,
        ByRefSig byRefObjectSig,
        MethodDef packR4,
        MethodDef packR8) =>
        AddParameterizedHelper(
            vmType,
            "<du_" + index + ">",
            MethodSig.CreateStatic(
                dest.CorLibTypes.Boolean,
                objectSig,
                new ByRefSig(dest.CorLibTypes.Int64),
                byRefObjectSig,
                new ByRefSig(dest.CorLibTypes.Byte)),
            4,
            body =>
            {
                if (!isValueType ||
                    kind == VmStaticDispatchRules.VmKindRef ||
                    kind == VmStaticDispatchRules.VmKindStruct)
                {
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                    body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_I8));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    if (isValueType)
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, type));
                        body.Instructions.Add(Instruction.Create(OpCodes.Box, type));
                    }
                    else
                    {
                        body.Instructions.Add(Instruction.Create(OpCodes.Castclass, type));
                    }

                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
                    body.Instructions.Add(Instruction.CreateLdcI4(VmStaticDispatchRules.VmTypeO));
                    body.Instructions.Add(Instruction.Create(OpCodes.Stind_I1));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                    body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                    return;
                }

                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_Ref));

                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, type));

                byte vmTypeCode;
                switch (kind)
                {
                    case VmStaticDispatchRules.VmKindI8:
                    case VmStaticDispatchRules.VmKindU8:
                        vmTypeCode = VmStaticDispatchRules.VmTypeI8;
                        break;
                    case VmStaticDispatchRules.VmKindNativeInt:
                        body.Instructions.Add(VmStaticDispatchRules.IsUIntPtrTypeDefOrRef(type)
                            ? Instruction.Create(OpCodes.Conv_U8)
                            : Instruction.Create(OpCodes.Conv_I8));
                        vmTypeCode = VmStaticDispatchRules.VmTypeI8;
                        break;
                    case VmStaticDispatchRules.VmKindR4:
                        body.Instructions.Add(Instruction.Create(OpCodes.Call, packR4));
                        vmTypeCode = VmStaticDispatchRules.VmTypeR4;
                        break;
                    case VmStaticDispatchRules.VmKindR8:
                        body.Instructions.Add(Instruction.Create(OpCodes.Call, packR8));
                        vmTypeCode = VmStaticDispatchRules.VmTypeR8;
                        break;
                    default:
                        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
                        vmTypeCode = VmStaticDispatchRules.VmTypeI4;
                        break;
                }

                body.Instructions.Add(Instruction.Create(OpCodes.Stind_I8));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
                body.Instructions.Add(Instruction.CreateLdcI4(vmTypeCode));
                body.Instructions.Add(Instruction.Create(OpCodes.Stind_I1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            });

    private static void EmitCastOrUnbox(CilBody body, TypeSig sig)
    {
        if (VmStaticDispatchRules.IsUIntPtrSig(sig))
        {
            var intPtrRef = sig.Module?.CorLibTypes.IntPtr.ToTypeDefOrRef()
                ?? throw new InvalidOperationException("Virtualization failed: missing CorLib IntPtr type.");
            body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, intPtrRef));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        }
        else if (sig.IsValueType)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, sig.ToTypeDefOrRef()));
        }
        else if (sig.ElementType != ElementType.Object)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Castclass, sig.ToTypeDefOrRef()));
        }
    }

    private static bool IsTypeDefOrRefValueType(ITypeDefOrRef type, ModuleDef dest)
    {
        if (VmStaticDispatchRules.TryClassifyTypeDefOrRef(type, dest, out _, out var isValueType, out _))
            return isValueType;
        if (type is TypeSpec spec && spec.TypeSig is not null)
            return spec.TypeSig.IsValueType;
        return type.IsValueType;
    }

    private static TypeDef? UnwrapTypeDef(ITypeDefOrRef type)
    {
        if (type is TypeSpec spec)
        {
            var sig = spec.TypeSig?.RemovePinnedAndModifiers();
            if (sig is GenericInstSig gi)
                return gi.GenericType?.TypeDefOrRef?.ResolveTypeDef();
            return sig?.ToTypeDefOrRef()?.ResolveTypeDef();
        }

        return type.ResolveTypeDef();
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
