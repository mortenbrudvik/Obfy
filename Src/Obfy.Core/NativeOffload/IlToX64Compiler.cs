using Obfy.Core.Utilities;
using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.NativeOffload;

internal enum NativeAbi
{
    Win64,
    SysVAmd64
}

internal enum NativeStackKind : byte
{
    I4,
    I8,
    R4,
    R8
}

internal sealed class NativeFrameState
{
    public NativeStackKind[] Stack { get; }
    public int Depth => Stack.Length;

    public NativeFrameState(NativeStackKind[] stack) => Stack = stack;

    public bool Matches(NativeFrameState other)
    {
        if (Stack.Length != other.Stack.Length)
            return false;
        for (var i = 0; i < Stack.Length; i++)
        {
            if (Stack[i] != other.Stack[i])
                return false;
        }

        return true;
    }
}

internal sealed record NativeOffloadPlan(
    Instruction[] Instructions,
    Dictionary<Instruction, int> IndexByInstr,
    NativeFrameState[] EntryStates,
    ElementType[] ParamTypes,
    ElementType[] LocalTypes,
    ElementType ReturnType,
    int MaxStack,
    bool HasDivRem);

/// <summary>
/// Pure-C# ahead-of-time IL-to-x86-64 compiler for pure static primitive integer/boolean/native-int/floating-point
/// leaf methods. Verifies stack heights and ECMA-335 <c>I4</c>/<c>I8</c>/<c>R4</c>/<c>R8</c> operand types statically
/// before emitting position-independent machine code for both Win64 and SysV AMD64 ABIs.
/// </summary>
internal static class IlToX64Compiler
{
    internal const int MaxFrameSize = 4096;
    private const int MinInstructionCount = 3;
    private const int MaxParameters = 8;
    private const int MaxDivRemParameters = MaxParameters - 1;

    private static readonly X64Reg[] Win64ArgRegs =
        [X64Reg.Rcx, X64Reg.Rdx, X64Reg.R8, X64Reg.R9];

    private static readonly X64Reg[] SysVArgRegs =
        [X64Reg.Rdi, X64Reg.Rsi, X64Reg.Rdx, X64Reg.Rcx, X64Reg.R8, X64Reg.R9];

    private static readonly X64Reg[] ScratchRegPool =
        [X64Reg.Rax, X64Reg.Rcx, X64Reg.Rdx, X64Reg.R8, X64Reg.R9, X64Reg.R10, X64Reg.R11];

    private static readonly X64Reg[] NonRcxScratchPool =
        [X64Reg.Rax, X64Reg.Rdx, X64Reg.R8, X64Reg.R9, X64Reg.R10, X64Reg.R11];

    // XMM0..XMM5 are volatile (caller-saved) on BOTH Win64 and SysV AMD64.
    private static readonly X64XmmReg[] ScratchXmmPool =
        [X64XmmReg.Xmm0, X64XmmReg.Xmm1, X64XmmReg.Xmm2, X64XmmReg.Xmm3, X64XmmReg.Xmm4, X64XmmReg.Xmm5];

    public static (bool Eligible, string? SkipReason) CheckEligibility(MethodDef method, ModuleDef module)
    {
        return TryVerify(method, module, out _, out var reason)
            ? (true, null)
            : (false, reason);
    }

    public static bool TryCompile(
        MethodDef method,
        ModuleDef module,
        NativeAbi abi,
        out byte[] code,
        out string? skipReason) =>
        TryCompile(method, module, abi, out code, out _, out skipReason);

    public static bool TryCompile(
        MethodDef method,
        ModuleDef module,
        NativeAbi abi,
        out byte[] code,
        out bool hasDivRem,
        out string? skipReason)
    {
        code = [];
        hasDivRem = false;
        if (!TryVerify(method, module, out var plan, out skipReason))
            return false;

        hasDivRem = plan!.HasDivRem;
        code = Emit(plan, abi);
        skipReason = null;
        return true;
    }

    internal static bool TryVerify(
        MethodDef method,
        ModuleDef module,
        out NativeOffloadPlan? plan,
        out string? skipReason)
    {
        plan = null;

        if (!method.IsStatic)
            return Fail("instance method", out skipReason);
        if (!method.HasBody || method.Body is null)
            return Fail("no IL body", out skipReason);
        if (method.Body.Instructions.Count < MinInstructionCount)
            return Fail("fewer than 3 IL instructions", out skipReason);
        if (method.IsPinvokeImpl || method.IsNative || method.IsUnmanaged || method.IsAbstract)
            return Fail("non-managed or abstract method", out skipReason);
        if (method.HasGenericParameters || HasGenericDeclaringType(method.DeclaringType))
            return Fail("generic method or declaring type", out skipReason);
        if (method.IsStaticConstructor || method.IsSpecialName || method.IsRuntimeSpecialName)
            return Fail("special or constructor method", out skipReason);
        if (ReferenceEquals(method, module.EntryPoint))
            return Fail("module entry point", out skipReason);
        if (method.MethodSig is null)
            return Fail("missing method signature", out skipReason);
        if ((method.MethodSig.CallingConvention & CallingConvention.Mask) != CallingConvention.Default)
            return Fail("unsupported calling convention", out skipReason);
        if (method.Body.ExceptionHandlers.Count > 0)
            return Fail("contains exception handlers", out skipReason);
        if (method.Parameters.Count > MaxParameters)
            return Fail($"more than {MaxParameters} parameters", out skipReason);

        if (!TryGetPrimitiveType(method.MethodSig.RetType, allowVoid: true, allowPointer: true, allowByRef: false, out var retType))
            return Fail($"unsupported return type '{method.MethodSig.RetType}'", out skipReason);

        var paramTypes = new ElementType[method.Parameters.Count];
        for (var i = 0; i < method.Parameters.Count; i++)
        {
            var pType = method.Parameters[i].Type;
            if (!TryGetPrimitiveType(pType, allowVoid: false, allowPointer: true, allowByRef: true, out paramTypes[i]))
                return Fail($"unsupported parameter type '{pType}'", out skipReason);
        }

        var localTypes = new ElementType[method.Body.Variables.Count];
        for (var i = 0; i < method.Body.Variables.Count; i++)
        {
            var lType = method.Body.Variables[i].Type;
            if (!TryGetPrimitiveType(lType, allowVoid: false, allowPointer: true, allowByRef: true, out localTypes[i]))
                return Fail($"unsupported local variable type '{lType}'", out skipReason);
        }

        var instructions = method.Body.Instructions.ToArray();
        var indexByInstr = new Dictionary<Instruction, int>(instructions.Length);
        for (var i = 0; i < instructions.Length; i++)
        {
            indexByInstr[instructions[i]] = i;
            var opCode = instructions[i].OpCode.Code;
            if (!IsAllowedOpcode(opCode))
                return Fail($"unsupported opcode '{instructions[i].OpCode}'", out skipReason);
        }

        var entryStates = new NativeFrameState?[instructions.Length];
        var worklist = new Queue<int>();
        entryStates[0] = new NativeFrameState([]);
        worklist.Enqueue(0);
        var maxStack = 0;

        while (worklist.Count > 0)
        {
            var idx = worklist.Dequeue();
            var instr = instructions[idx];
            var state = entryStates[idx]!;
            if (!TryStepVerifier(
                    instr, idx, instructions, indexByInstr, state, paramTypes, localTypes, retType,
                    out var fallthrough, out var branchTargets, out var nextState, out var error))
            {
                return Fail(error!, out skipReason);
            }

            if (nextState is not null && nextState.Depth > maxStack)
                maxStack = nextState.Depth;

            if (fallthrough)
            {
                var nextIdx = idx + 1;
                if (nextIdx >= instructions.Length)
                    return Fail("control flow falls off end of method", out skipReason);
                if (!MergeState(entryStates, worklist, nextIdx, nextState!, out error))
                    return Fail(error!, out skipReason);
            }

            if (branchTargets is not null)
            {
                foreach (var targetIdx in branchTargets)
                {
                    if (!MergeState(entryStates, worklist, targetIdx, nextState!, out error))
                        return Fail(error!, out skipReason);
                }
            }
        }

        var finalized = new NativeFrameState[instructions.Length];
        var hasDivRem = false;
        for (var i = 0; i < instructions.Length; i++)
        {
            if (entryStates[i] is null)
                return Fail("contains unreachable IL instructions", out skipReason);
            finalized[i] = entryStates[i]!;

            var opCode = instructions[i].OpCode.Code;
            if (opCode is Code.Div or Code.Rem or Code.Div_Un or Code.Rem_Un)
            {
                var lhsKind = finalized[i].Stack[finalized[i].Depth - 2];
                if (!IsFloat(lhsKind))
                    hasDivRem = true;
            }
        }

        if (hasDivRem && method.Parameters.Count > MaxDivRemParameters)
            return Fail($"more than {MaxDivRemParameters} parameters with div/rem fault output", out skipReason);

        var totalParams = paramTypes.Length + (hasDivRem ? 1 : 0);
        var usedBytes = ((long)totalParams + localTypes.Length + maxStack) * 8L;
        var alignedFrameSize = (usedBytes + 15L) & ~15L;
        if (alignedFrameSize > MaxFrameSize)
            return Fail("stack frame exceeds 4096-byte leaf limit", out skipReason);

        plan = new NativeOffloadPlan(instructions, indexByInstr, finalized, paramTypes, localTypes, retType, maxStack, hasDivRem);
        skipReason = null;
        return true;
    }

    private static bool MergeState(
        NativeFrameState?[] entryStates,
        Queue<int> worklist,
        int targetIdx,
        NativeFrameState incoming,
        out string? error)
    {
        if (entryStates[targetIdx] is null)
        {
            entryStates[targetIdx] = incoming;
            worklist.Enqueue(targetIdx);
            error = null;
            return true;
        }

        if (!entryStates[targetIdx]!.Matches(incoming))
        {
            error = $"stack mismatch at IL index {targetIdx}";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryStepVerifier(
        Instruction instr,
        int idx,
        Instruction[] instructions,
        Dictionary<Instruction, int> indexByInstr,
        NativeFrameState state,
        ElementType[] paramTypes,
        ElementType[] localTypes,
        ElementType retType,
        out bool fallthrough,
        out int[]? branchTargets,
        out NativeFrameState? nextState,
        out string? error)
    {
        fallthrough = true;
        branchTargets = null;
        nextState = null;
        error = null;

        var stack = new List<NativeStackKind>(state.Stack);
        var code = instr.OpCode.Code;

        bool Pop(out NativeStackKind kind, out string? popErr)
        {
            if (stack.Count == 0)
            {
                kind = default;
                popErr = $"stack underflow at {instr.OpCode} (IL index {idx})";
                return false;
            }

            kind = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            popErr = null;
            return true;
        }

        bool TryTarget(object? operand, out int targetIdx, out string? tgtErr)
        {
            if (operand is Instruction target && indexByInstr.TryGetValue(target, out targetIdx))
            {
                tgtErr = null;
                return true;
            }

            targetIdx = -1;
            tgtErr = $"invalid branch target at IL index {idx}";
            return false;
        }

        static bool IsCompatibleStore(NativeStackKind valKind, NativeStackKind expected) =>
            valKind == expected || (IsFloat(valKind) && IsFloat(expected));

        switch (code)
        {
            case Code.Nop:
                break;

            case Code.Ldarg:
            case Code.Ldarg_S:
            case Code.Ldarg_0:
            case Code.Ldarg_1:
            case Code.Ldarg_2:
            case Code.Ldarg_3:
                {
                    if (!TryGetArgIndex(instr, code, paramTypes.Length, out var argIdx, out error))
                        return false;
                    stack.Add(ToStackKind(paramTypes[argIdx]));
                    break;
                }

            case Code.Starg:
            case Code.Starg_S:
                {
                    if (!TryGetArgIndex(instr, code, paramTypes.Length, out var argIdx, out error))
                        return false;
                    if (!Pop(out var valKind, out error))
                        return false;
                    var expected = ToStackKind(paramTypes[argIdx]);
                    if (!IsCompatibleStore(valKind, expected))
                    {
                        error = $"starg type mismatch at IL index {idx} ({valKind} -> {expected})";
                        return false;
                    }
                    break;
                }

            case Code.Ldloc:
            case Code.Ldloc_S:
            case Code.Ldloc_0:
            case Code.Ldloc_1:
            case Code.Ldloc_2:
            case Code.Ldloc_3:
                {
                    if (!TryGetLocalIndex(instr, code, localTypes.Length, out var locIdx, out error))
                        return false;
                    stack.Add(ToStackKind(localTypes[locIdx]));
                    break;
                }

            case Code.Stloc:
            case Code.Stloc_S:
            case Code.Stloc_0:
            case Code.Stloc_1:
            case Code.Stloc_2:
            case Code.Stloc_3:
                {
                    if (!TryGetLocalIndex(instr, code, localTypes.Length, out var locIdx, out error))
                        return false;
                    if (!Pop(out var valKind, out error))
                        return false;
                    var expected = ToStackKind(localTypes[locIdx]);
                    if (!IsCompatibleStore(valKind, expected))
                    {
                        error = $"stloc type mismatch at IL index {idx} ({valKind} -> {expected})";
                        return false;
                    }
                    break;
                }

            case Code.Ldarga:
            case Code.Ldarga_S:
                {
                    if (!TryGetArgIndex(instr, code, paramTypes.Length, out _, out error))
                        return false;
                    stack.Add(NativeStackKind.I8);
                    break;
                }

            case Code.Ldloca:
            case Code.Ldloca_S:
                {
                    if (!TryGetLocalIndex(instr, code, localTypes.Length, out _, out error))
                        return false;
                    stack.Add(NativeStackKind.I8);
                    break;
                }

            case Code.Ldind_I1:
            case Code.Ldind_U1:
            case Code.Ldind_I2:
            case Code.Ldind_U2:
            case Code.Ldind_I4:
            case Code.Ldind_U4:
                {
                    if (!Pop(out var addrKind, out error))
                        return false;
                    if (addrKind != NativeStackKind.I8)
                    {
                        error = $"ldind address must be native int (I8) at IL index {idx}";
                        return false;
                    }
                    stack.Add(NativeStackKind.I4);
                    break;
                }

            case Code.Ldind_I8:
            case Code.Ldind_I:
                {
                    if (!Pop(out var addrKind, out error))
                        return false;
                    if (addrKind != NativeStackKind.I8)
                    {
                        error = $"ldind address must be native int (I8) at IL index {idx}";
                        return false;
                    }
                    stack.Add(NativeStackKind.I8);
                    break;
                }

            case Code.Ldind_R4:
                {
                    if (!Pop(out var addrKind, out error))
                        return false;
                    if (addrKind != NativeStackKind.I8)
                    {
                        error = $"ldind.r4 address must be native int (I8) at IL index {idx}";
                        return false;
                    }
                    stack.Add(NativeStackKind.R4);
                    break;
                }

            case Code.Ldind_R8:
                {
                    if (!Pop(out var addrKind, out error))
                        return false;
                    if (addrKind != NativeStackKind.I8)
                    {
                        error = $"ldind.r8 address must be native int (I8) at IL index {idx}";
                        return false;
                    }
                    stack.Add(NativeStackKind.R8);
                    break;
                }

            case Code.Stind_I1:
            case Code.Stind_I2:
            case Code.Stind_I4:
                {
                    if (!Pop(out var valKind, out error) || !Pop(out var addrKind, out error))
                        return false;
                    if (addrKind != NativeStackKind.I8 || valKind != NativeStackKind.I4)
                    {
                        error = $"stind type mismatch at IL index {idx} (addr={addrKind}, val={valKind})";
                        return false;
                    }
                    break;
                }

            case Code.Stind_I8:
            case Code.Stind_I:
                {
                    if (!Pop(out var valKind, out error) || !Pop(out var addrKind, out error))
                        return false;
                    if (addrKind != NativeStackKind.I8 || valKind != NativeStackKind.I8)
                    {
                        error = $"stind.i8 type mismatch at IL index {idx} (addr={addrKind}, val={valKind})";
                        return false;
                    }
                    break;
                }

            case Code.Stind_R4:
            case Code.Stind_R8:
                {
                    if (!Pop(out var valKind, out error) || !Pop(out var addrKind, out error))
                        return false;
                    if (addrKind != NativeStackKind.I8 || !IsFloat(valKind))
                    {
                        error = $"stind float type mismatch at IL index {idx} (addr={addrKind}, val={valKind})";
                        return false;
                    }
                    break;
                }

            case Code.Ldc_I4:
            case Code.Ldc_I4_S:
            case Code.Ldc_I4_0:
            case Code.Ldc_I4_1:
            case Code.Ldc_I4_2:
            case Code.Ldc_I4_3:
            case Code.Ldc_I4_4:
            case Code.Ldc_I4_5:
            case Code.Ldc_I4_6:
            case Code.Ldc_I4_7:
            case Code.Ldc_I4_8:
            case Code.Ldc_I4_M1:
                stack.Add(NativeStackKind.I4);
                break;

            case Code.Ldc_I8:
                stack.Add(NativeStackKind.I8);
                break;

            case Code.Ldc_R4:
                if (instr.Operand is not float)
                {
                    error = $"invalid ldc.r4 operand at IL index {idx}";
                    return false;
                }
                stack.Add(NativeStackKind.R4);
                break;

            case Code.Ldc_R8:
                if (instr.Operand is not double)
                {
                    error = $"invalid ldc.r8 operand at IL index {idx}";
                    return false;
                }
                stack.Add(NativeStackKind.R8);
                break;

            case Code.Dup:
                if (stack.Count == 0)
                {
                    error = $"stack underflow at dup (IL index {idx})";
                    return false;
                }
                stack.Add(stack[^1]);
                break;

            case Code.Pop:
                if (!Pop(out _, out error))
                    return false;
                break;

            case Code.Add:
            case Code.Sub:
            case Code.Mul:
            case Code.Div:
                {
                    if (!Pop(out var rhs, out error) || !Pop(out var lhs, out error))
                        return false;
                    if (IsFloat(lhs) && IsFloat(rhs))
                    {
                        stack.Add(lhs == NativeStackKind.R8 || rhs == NativeStackKind.R8
                            ? NativeStackKind.R8
                            : NativeStackKind.R4);
                        break;
                    }
                    if (!IsFloat(lhs) && !IsFloat(rhs) &&
                        code is Code.Add or Code.Sub or Code.Mul &&
                        lhs != rhs)
                    {
                        // ECMA-335 III.1.5: native int +/-/* int32 yields native int (I8).
                        stack.Add(NativeStackKind.I8);
                        break;
                    }
                    if (IsFloat(lhs) || IsFloat(rhs) || lhs != rhs)
                    {
                        error = $"mixed operand types ({lhs}, {rhs}) at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    stack.Add(lhs);
                    break;
                }

            case Code.Div_Un:
            case Code.Rem:
            case Code.Rem_Un:
            case Code.And:
            case Code.Or:
            case Code.Xor:
                {
                    if (!Pop(out var rhs, out error) || !Pop(out var lhs, out error))
                        return false;
                    if (IsFloat(lhs) || IsFloat(rhs))
                    {
                        error = $"floating-point {instr.OpCode} is not supported (IL index {idx})";
                        return false;
                    }
                    if (lhs != rhs)
                    {
                        error = $"mixed I4/I8 operand types at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    stack.Add(lhs);
                    break;
                }

            case Code.Neg:
                if (!Pop(out var negKind, out error))
                    return false;
                stack.Add(negKind);
                break;

            case Code.Not:
                if (!Pop(out var notKind, out error))
                    return false;
                if (IsFloat(notKind))
                {
                    error = $"floating-point not is not supported (IL index {idx})";
                    return false;
                }
                stack.Add(notKind);
                break;

            case Code.Shl:
            case Code.Shr:
            case Code.Shr_Un:
                {
                    if (!Pop(out var shiftKind, out error) || !Pop(out var valKind, out error))
                        return false;
                    if (IsFloat(valKind))
                    {
                        error = $"floating-point shift is not supported at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    if (shiftKind != NativeStackKind.I4)
                    {
                        error = $"shift amount must be I4 at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    stack.Add(valKind);
                    break;
                }

            case Code.Conv_I1:
            case Code.Conv_U1:
            case Code.Conv_I2:
            case Code.Conv_U2:
            case Code.Conv_I4:
            case Code.Conv_U4:
                if (!Pop(out _, out error))
                    return false;
                stack.Add(NativeStackKind.I4);
                break;

            case Code.Conv_I8:
            case Code.Conv_U8:
            case Code.Conv_I:
            case Code.Conv_U:
                if (!Pop(out _, out error))
                    return false;
                stack.Add(NativeStackKind.I8);
                break;

            case Code.Conv_R4:
                if (!Pop(out _, out error))
                    return false;
                stack.Add(NativeStackKind.R4);
                break;

            case Code.Conv_R8:
                if (!Pop(out _, out error))
                    return false;
                stack.Add(NativeStackKind.R8);
                break;

            case Code.Conv_R_Un:
                if (!Pop(out var convUnSrc, out error))
                    return false;
                if (IsFloat(convUnSrc))
                {
                    error = $"conv.r.un requires integer operand at IL index {idx}";
                    return false;
                }
                stack.Add(NativeStackKind.R8);
                break;

            case Code.Ceq:
            case Code.Cgt:
            case Code.Cgt_Un:
            case Code.Clt:
            case Code.Clt_Un:
                {
                    if (!Pop(out var rhs, out error) || !Pop(out var lhs, out error))
                        return false;
                    if (!(IsFloat(lhs) && IsFloat(rhs)) && (IsFloat(lhs) || IsFloat(rhs) || lhs != rhs))
                    {
                        error = $"mixed comparison operands ({lhs}, {rhs}) at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    stack.Add(NativeStackKind.I4);
                    break;
                }

            case Code.Br:
            case Code.Br_S:
                {
                    if (!TryTarget(instr.Operand, out var targetIdx, out error))
                        return false;
                    fallthrough = false;
                    branchTargets = [targetIdx];
                    break;
                }

            case Code.Brfalse:
            case Code.Brfalse_S:
            case Code.Brtrue:
            case Code.Brtrue_S:
                {
                    if (!Pop(out var condKind, out error))
                        return false;
                    if (IsFloat(condKind))
                    {
                        error = $"floating-point {instr.OpCode} is not supported (IL index {idx})";
                        return false;
                    }
                    if (!TryTarget(instr.Operand, out var targetIdx, out error))
                        return false;
                    branchTargets = [targetIdx];
                    break;
                }

            case Code.Beq:
            case Code.Beq_S:
            case Code.Bne_Un:
            case Code.Bne_Un_S:
            case Code.Bge:
            case Code.Bge_S:
            case Code.Bge_Un:
            case Code.Bge_Un_S:
            case Code.Bgt:
            case Code.Bgt_S:
            case Code.Bgt_Un:
            case Code.Bgt_Un_S:
            case Code.Ble:
            case Code.Ble_S:
            case Code.Ble_Un:
            case Code.Ble_Un_S:
            case Code.Blt:
            case Code.Blt_S:
            case Code.Blt_Un:
            case Code.Blt_Un_S:
                {
                    if (!Pop(out var rhs, out error) || !Pop(out var lhs, out error))
                        return false;
                    if (!(IsFloat(lhs) && IsFloat(rhs)) && (IsFloat(lhs) || IsFloat(rhs) || lhs != rhs))
                    {
                        error = $"mixed branch comparison ({lhs}, {rhs}) at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    if (!TryTarget(instr.Operand, out var targetIdx, out error))
                        return false;
                    branchTargets = [targetIdx];
                    break;
                }

            case Code.Switch:
                {
                    if (!Pop(out var indexKind, out error))
                        return false;
                    if (indexKind != NativeStackKind.I4)
                    {
                        error = $"switch index must be I4 at IL index {idx}";
                        return false;
                    }

                    if (instr.Operand is not Instruction[] targets || targets.Length == 0)
                    {
                        error = $"invalid switch targets at IL index {idx}";
                        return false;
                    }

                    var targetIndices = new int[targets.Length];
                    for (var i = 0; i < targets.Length; i++)
                    {
                        if (!TryTarget(targets[i], out targetIndices[i], out error))
                            return false;
                    }

                    branchTargets = targetIndices;
                    break;
                }

            case Code.Ret:
                {
                    if (retType == ElementType.Void)
                    {
                        if (stack.Count != 0)
                        {
                            error = $"non-empty stack at void ret (IL index {idx})";
                            return false;
                        }
                    }
                    else
                    {
                        if (stack.Count != 1)
                        {
                            error = $"expected stack depth 1 at ret (got {stack.Count}) at IL index {idx}";
                            return false;
                        }

                        var expected = ToStackKind(retType);
                        if (!IsCompatibleStore(stack[0], expected))
                        {
                            error = $"ret type mismatch at IL index {idx} ({stack[0]} -> {expected})";
                            return false;
                        }

                        stack.Clear();
                    }

                    fallthrough = false;
                    break;
                }

            default:
                error = $"unsupported opcode '{instr.OpCode}'";
                return false;
        }

        nextState = new NativeFrameState(stack.ToArray());
        return true;
    }

    internal static byte[] Emit(NativeOffloadPlan plan, NativeAbi abi)
    {
        var asm = new X64Assembler();
        var paramCount = plan.ParamTypes.Length;
        var totalParamCount = paramCount + (plan.HasDivRem ? 1 : 0);
        var localCount = plan.LocalTypes.Length;
        var maxStack = plan.MaxStack;

        var paramDisp = new int[totalParamCount];
        var localDisp = new int[localCount];
        var evalDisp = new int[maxStack];

        // AUD-018: Randomize frame slot layout with optional decoy padding slots while staying within MaxFrameSize.
        var usedSlots = totalParamCount + localCount + maxStack;
        var maxSlotsAllowed = MaxFrameSize / 8;
        var maxExtraPad = Math.Min(4, Math.Max(0, maxSlotsAllowed - usedSlots));
        var padSlots = maxExtraPad > 0 ? ObfyRandom.GetInt32(1, maxExtraPad + 1) : 0;
        var totalSlots = usedSlots + padSlots;
        var allDisps = new int[totalSlots];
        for (var i = 0; i < totalSlots; i++)
            allDisps[i] = -((i + 1) * 8);
        for (var i = totalSlots - 1; i > 0; i--)
        {
            var j = ObfyRandom.GetInt32(i + 1);
            (allDisps[i], allDisps[j]) = (allDisps[j], allDisps[i]);
        }

        var slotCursor = 0;
        for (var i = 0; i < totalParamCount; i++)
            paramDisp[i] = allDisps[slotCursor++];

        var faultSlotDisp = plan.HasDivRem ? paramDisp[paramCount] : 0;

        for (var i = 0; i < localCount; i++)
            localDisp[i] = allDisps[slotCursor++];

        for (var i = 0; i < maxStack; i++)
            evalDisp[i] = allDisps[slotCursor++];

        var usedBytes = totalSlots * 8;
        var frameSize = (usedBytes + 15) & ~15;

        asm.EmitPrologue(frameSize);

        // Save register parameters first to avoid clobbering any incoming register (especially RDI/RSI on SysV).
        var stackCopyReg = PickOneFrom(X64Reg.Rax, X64Reg.R10, X64Reg.R11);
        if (abi == NativeAbi.Win64)
        {
            var regArgCount = Math.Min(totalParamCount, Win64ArgRegs.Length);
            for (var i = 0; i < regArgCount; i++)
            {
                if (i < paramCount && plan.ParamTypes[i] == ElementType.R4)
                    asm.MovssStore(X64Reg.Rbp, paramDisp[i], (X64XmmReg)i);
                else if (i < paramCount && plan.ParamTypes[i] == ElementType.R8)
                    asm.MovsdStore(X64Reg.Rbp, paramDisp[i], (X64XmmReg)i);
                else
                    asm.MovRbpFromR64(paramDisp[i], Win64ArgRegs[i]);
            }

            for (var i = regArgCount; i < totalParamCount; i++)
            {
                var callerDisp = 0x30 + (i - regArgCount) * 8;
                asm.MovR64FromRbp(stackCopyReg, callerDisp);
                asm.MovRbpFromR64(paramDisp[i], stackCopyReg);
            }
        }
        else
        {
            var intIdx = 0;
            var fpIdx = 0;
            var stackIdx = 0;
            List<(int ParamIndex, int CallerDisp)>? stackArgs = null;

            for (var i = 0; i < totalParamCount; i++)
            {
                if (i < paramCount && plan.ParamTypes[i] == ElementType.R4)
                {
                    if (fpIdx < 8)
                        asm.MovssStore(X64Reg.Rbp, paramDisp[i], (X64XmmReg)fpIdx++);
                    else
                        (stackArgs ??= new()).Add((i, 0x10 + stackIdx++ * 8));
                }
                else if (i < paramCount && plan.ParamTypes[i] == ElementType.R8)
                {
                    if (fpIdx < 8)
                        asm.MovsdStore(X64Reg.Rbp, paramDisp[i], (X64XmmReg)fpIdx++);
                    else
                        (stackArgs ??= new()).Add((i, 0x10 + stackIdx++ * 8));
                }
                else
                {
                    if (intIdx < SysVArgRegs.Length)
                        asm.MovRbpFromR64(paramDisp[i], SysVArgRegs[intIdx++]);
                    else
                        (stackArgs ??= new()).Add((i, 0x10 + stackIdx++ * 8));
                }
            }

            if (stackArgs is not null)
            {
                foreach (var (paramIndex, callerDisp) in stackArgs)
                {
                    asm.MovR64FromRbp(stackCopyReg, callerDisp);
                    asm.MovRbpFromR64(paramDisp[paramIndex], stackCopyReg);
                }
            }
        }

        var faultEpilogueLabel = plan.HasDivRem ? asm.DefineLabel() : -1;

        // Normalize sub-32-bit incoming integer parameters once in their frame slots.
        for (var i = 0; i < paramCount; i++)
        {
            var pType = plan.ParamTypes[i];
            if (pType is ElementType.I8 or ElementType.U8 or ElementType.I or ElementType.U or ElementType.R4 or ElementType.R8)
                continue;

            var rNorm = PickScratchReg();
            asm.MovR64FromRbp(rNorm, paramDisp[i]);
            NormalizeValueInReg(asm, rNorm, pType, canonicalizeBool: true);
            asm.MovRbpFromR64(paramDisp[i], rNorm);
        }

        // Zero-initialize all locals (.locals init semantics).
        if (localCount > 0)
        {
            var rZero = PickScratchReg();
            asm.Xor32(rZero, rZero);
            for (var i = 0; i < localCount; i++)
                asm.MovRbpFromR64(localDisp[i], rZero);
        }

        var labels = new int[plan.Instructions.Length];
        for (var i = 0; i < labels.Length; i++)
            labels[i] = asm.DefineLabel();

        for (var idx = 0; idx < plan.Instructions.Length; idx++)
        {
            asm.MarkLabel(labels[idx]);
            var instr = plan.Instructions[idx];
            var entry = plan.EntryStates[idx];
            var depth = entry.Depth;
            var code = instr.OpCode.Code;

            switch (code)
            {
                case Code.Nop:
                    break;

                case Code.Ldarg:
                case Code.Ldarg_S:
                case Code.Ldarg_0:
                case Code.Ldarg_1:
                case Code.Ldarg_2:
                case Code.Ldarg_3:
                    {
                        TryGetArgIndex(instr, code, paramCount, out var argIdx, out _);
                        var r = PickScratchReg();
                        asm.MovR64FromRbp(r, paramDisp[argIdx]);
                        NormalizeValueInReg(asm, r, plan.ParamTypes[argIdx], canonicalizeBool: false);
                        asm.MovRbpFromR64(evalDisp[depth], r);
                        break;
                    }

                case Code.Starg:
                case Code.Starg_S:
                    {
                        TryGetArgIndex(instr, code, paramCount, out var argIdx, out _);
                        var dstType = plan.ParamTypes[argIdx];
                        var srcKind = entry.Stack[depth - 1];
                        EmitStoreSlot(asm, evalDisp[depth - 1], paramDisp[argIdx], srcKind, dstType);
                        break;
                    }

                case Code.Ldloc:
                case Code.Ldloc_S:
                case Code.Ldloc_0:
                case Code.Ldloc_1:
                case Code.Ldloc_2:
                case Code.Ldloc_3:
                    {
                        TryGetLocalIndex(instr, code, localCount, out var locIdx, out _);
                        var r = PickScratchReg();
                        asm.MovR64FromRbp(r, localDisp[locIdx]);
                        NormalizeValueInReg(asm, r, plan.LocalTypes[locIdx], canonicalizeBool: false);
                        asm.MovRbpFromR64(evalDisp[depth], r);
                        break;
                    }

                case Code.Stloc:
                case Code.Stloc_S:
                case Code.Stloc_0:
                case Code.Stloc_1:
                case Code.Stloc_2:
                case Code.Stloc_3:
                    {
                        TryGetLocalIndex(instr, code, localCount, out var locIdx, out _);
                        var dstType = plan.LocalTypes[locIdx];
                        var srcKind = entry.Stack[depth - 1];
                        EmitStoreSlot(asm, evalDisp[depth - 1], localDisp[locIdx], srcKind, dstType);
                        break;
                    }

                case Code.Ldarga:
                case Code.Ldarga_S:
                    {
                        TryGetArgIndex(instr, code, paramCount, out var argIdx, out _);
                        var rAddr = PickScratchReg();
                        asm.LeaR64FromRbp(rAddr, paramDisp[argIdx]);
                        asm.MovRbpFromR64(evalDisp[depth], rAddr);
                        break;
                    }

                case Code.Ldloca:
                case Code.Ldloca_S:
                    {
                        TryGetLocalIndex(instr, code, localCount, out var locIdx, out _);
                        var rAddr = PickScratchReg();
                        asm.LeaR64FromRbp(rAddr, localDisp[locIdx]);
                        asm.MovRbpFromR64(evalDisp[depth], rAddr);
                        break;
                    }

                case Code.Ldind_I1:
                case Code.Ldind_U1:
                case Code.Ldind_I2:
                case Code.Ldind_U2:
                case Code.Ldind_I4:
                case Code.Ldind_U4:
                case Code.Ldind_I8:
                case Code.Ldind_I:
                    {
                        PickTwoScratchRegs(out var rAddr, out var rVal);
                        asm.MovR64FromRbp(rAddr, evalDisp[depth - 1]);
                        switch (code)
                        {
                            case Code.Ldind_I1: asm.MovsxR32FromPtr8(rVal, rAddr); break;
                            case Code.Ldind_U1: asm.MovzxR32FromPtr8(rVal, rAddr); break;
                            case Code.Ldind_I2: asm.MovsxR32FromPtr16(rVal, rAddr); break;
                            case Code.Ldind_U2: asm.MovzxR32FromPtr16(rVal, rAddr); break;
                            case Code.Ldind_I4:
                            case Code.Ldind_U4: asm.MovR32FromPtr(rVal, rAddr); break;
                            default: asm.MovR64FromPtr(rVal, rAddr); break;
                        }
                        asm.MovRbpFromR64(evalDisp[depth - 1], rVal);
                        break;
                    }

                case Code.Ldind_R4:
                    {
                        var rAddr = PickScratchReg();
                        var xVal = PickScratchXmm();
                        asm.MovR64FromRbp(rAddr, evalDisp[depth - 1]);
                        asm.MovssLoadPtr(xVal, rAddr);
                        asm.MovssStore(X64Reg.Rbp, evalDisp[depth - 1], xVal);
                        break;
                    }

                case Code.Ldind_R8:
                    {
                        var rAddr = PickScratchReg();
                        var xVal = PickScratchXmm();
                        asm.MovR64FromRbp(rAddr, evalDisp[depth - 1]);
                        asm.MovsdLoadPtr(xVal, rAddr);
                        asm.MovsdStore(X64Reg.Rbp, evalDisp[depth - 1], xVal);
                        break;
                    }

                case Code.Stind_I1:
                case Code.Stind_I2:
                case Code.Stind_I4:
                case Code.Stind_I8:
                case Code.Stind_I:
                    {
                        PickTwoScratchRegs(out var rAddr, out var rVal);
                        asm.MovR64FromRbp(rAddr, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(rVal, evalDisp[depth - 1]);
                        switch (code)
                        {
                            case Code.Stind_I1: asm.MovPtrFromR8(rAddr, rVal); break;
                            case Code.Stind_I2: asm.MovPtrFromR16(rAddr, rVal); break;
                            case Code.Stind_I4: asm.MovPtrFromR32(rAddr, rVal); break;
                            default: asm.MovPtrFromR64(rAddr, rVal); break;
                        }
                        break;
                    }

                case Code.Stind_R4:
                    {
                        var rAddr = PickScratchReg();
                        var xVal = PickScratchXmm();
                        asm.MovR64FromRbp(rAddr, evalDisp[depth - 2]);
                        if (entry.Stack[depth - 1] == NativeStackKind.R8)
                        {
                            asm.MovsdLoad(xVal, X64Reg.Rbp, evalDisp[depth - 1]);
                            asm.Cvtsd2ss(xVal, xVal);
                        }
                        else
                        {
                            asm.MovssLoad(xVal, X64Reg.Rbp, evalDisp[depth - 1]);
                        }
                        asm.MovssStorePtr(rAddr, xVal);
                        break;
                    }

                case Code.Stind_R8:
                    {
                        var rAddr = PickScratchReg();
                        var xVal = PickScratchXmm();
                        asm.MovR64FromRbp(rAddr, evalDisp[depth - 2]);
                        if (entry.Stack[depth - 1] == NativeStackKind.R4)
                        {
                            asm.MovssLoad(xVal, X64Reg.Rbp, evalDisp[depth - 1]);
                            asm.Cvtss2sd(xVal, xVal);
                        }
                        else
                        {
                            asm.MovsdLoad(xVal, X64Reg.Rbp, evalDisp[depth - 1]);
                        }
                        asm.MovsdStorePtr(rAddr, xVal);
                        break;
                    }

                case Code.Ldc_I4:
                case Code.Ldc_I4_S:
                case Code.Ldc_I4_0:
                case Code.Ldc_I4_1:
                case Code.Ldc_I4_2:
                case Code.Ldc_I4_3:
                case Code.Ldc_I4_4:
                case Code.Ldc_I4_5:
                case Code.Ldc_I4_6:
                case Code.Ldc_I4_7:
                case Code.Ldc_I4_8:
                case Code.Ldc_I4_M1:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst32(asm, rDst, rTmp, instr.GetLdcI4Value());
                        asm.MovRbpFromR64(evalDisp[depth], rDst);
                        break;
                    }

                case Code.Ldc_I8:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst64(asm, rDst, rTmp, (long)instr.Operand);
                        asm.MovRbpFromR64(evalDisp[depth], rDst);
                        break;
                    }

                case Code.Ldc_R4:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst32(asm, rDst, rTmp, BitConverter.SingleToInt32Bits((float)instr.Operand));
                        asm.MovRbpFromR64(evalDisp[depth], rDst);
                        break;
                    }

                case Code.Ldc_R8:
                    {
                        PickTwoScratchRegs(out var rDst, out var rTmp);
                        EmitSplitConst64(asm, rDst, rTmp, BitConverter.DoubleToInt64Bits((double)instr.Operand));
                        asm.MovRbpFromR64(evalDisp[depth], rDst);
                        break;
                    }

                case Code.Dup:
                    {
                        var r = PickScratchReg();
                        asm.MovR64FromRbp(r, evalDisp[depth - 1]);
                        asm.MovRbpFromR64(evalDisp[depth], r);
                        break;
                    }

                case Code.Pop:
                    break;

                case Code.Add:
                case Code.Sub:
                case Code.And:
                case Code.Or:
                case Code.Xor:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IsFloat(lhsKind))
                        {
                            EmitFloatBinaryOp(asm, code, lhsKind, rhsKind, evalDisp[depth - 2], evalDisp[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8 || rhsKind == NativeStackKind.I8;
                        PickFourScratchRegs(out var rLhs, out var rRhs, out var rT1, out var rT2);
                        asm.MovR64FromRbp(rLhs, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(rRhs, evalDisp[depth - 1]);
                        if (is64 && lhsKind == NativeStackKind.I4)
                            asm.MovsxR64R32(rLhs, rLhs);
                        if (is64 && rhsKind == NativeStackKind.I4)
                            asm.MovsxR64R32(rRhs, rRhs);
                        EmitMbaBinaryOp(asm, code, is64, rLhs, rRhs, rT1, rT2);
                        asm.MovRbpFromR64(evalDisp[depth - 2], rT1);
                        break;
                    }

                case Code.Mul:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IsFloat(lhsKind))
                        {
                            EmitFloatBinaryOp(asm, code, lhsKind, rhsKind, evalDisp[depth - 2], evalDisp[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8 || rhsKind == NativeStackKind.I8;
                        PickTwoScratchRegs(out var rLhs, out var rRhs);
                        asm.MovR64FromRbp(rLhs, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(rRhs, evalDisp[depth - 1]);
                        if (is64 && lhsKind == NativeStackKind.I4)
                            asm.MovsxR64R32(rLhs, rLhs);
                        if (is64 && rhsKind == NativeStackKind.I4)
                            asm.MovsxR64R32(rRhs, rRhs);
                        if (is64) asm.Imul64(rLhs, rRhs); else asm.Imul32(rLhs, rRhs);
                        asm.MovRbpFromR64(evalDisp[depth - 2], rLhs);
                        break;
                    }

                case Code.Div:
                case Code.Div_Un:
                case Code.Rem:
                case Code.Rem_Un:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IsFloat(lhsKind))
                        {
                            EmitFloatBinaryOp(asm, code, lhsKind, rhsKind, evalDisp[depth - 2], evalDisp[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(X64Reg.Rcx, evalDisp[depth - 1]);
                        EmitDivRemFaultGuards(asm, code, is64, faultSlotDisp, faultEpilogueLabel);
                        EmitDivRemOp(asm, code, is64);
                        asm.MovRbpFromR64(evalDisp[depth - 2], X64Reg.Rax);
                        break;
                    }

                case Code.Neg:
                    {
                        var kind = entry.Stack[depth - 1];
                        if (kind == NativeStackKind.R4)
                        {
                            var r = PickScratchReg();
                            asm.MovR32FromRbp(r, evalDisp[depth - 1]);
                            asm.XorR32Imm32(r, unchecked((int)0x80000000));
                            asm.MovRbpFromR64(evalDisp[depth - 1], r);
                        }
                        else if (kind == NativeStackKind.R8)
                        {
                            PickTwoScratchRegs(out var r, out var rTmp);
                            asm.MovR64FromRbp(r, evalDisp[depth - 1]);
                            asm.MovR64Imm(rTmp, long.MinValue);
                            asm.Xor64(r, rTmp);
                            asm.MovRbpFromR64(evalDisp[depth - 1], r);
                        }
                        else
                        {
                            var is64 = kind == NativeStackKind.I8;
                            var r = PickScratchReg();
                            asm.MovR64FromRbp(r, evalDisp[depth - 1]);
                            if (is64) asm.Neg64(r); else asm.Neg32(r);
                            asm.MovRbpFromR64(evalDisp[depth - 1], r);
                        }
                        break;
                    }

                case Code.Not:
                    {
                        var is64 = entry.Stack[depth - 1] == NativeStackKind.I8;
                        var r = PickScratchReg();
                        asm.MovR64FromRbp(r, evalDisp[depth - 1]);
                        if (is64) asm.Not64(r); else asm.Not32(r);
                        asm.MovRbpFromR64(evalDisp[depth - 1], r);
                        break;
                    }

                case Code.Shl:
                case Code.Shr:
                case Code.Shr_Un:
                    {
                        var is64 = entry.Stack[depth - 2] == NativeStackKind.I8;
                        var rVal = NonRcxScratchPool[ObfyRandom.GetInt32(NonRcxScratchPool.Length)];
                        asm.MovR64FromRbp(rVal, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(X64Reg.Rcx, evalDisp[depth - 1]);
                        switch (code)
                        {
                            case Code.Shl:
                                if (is64) asm.Shl64ByCl(rVal); else asm.Shl32ByCl(rVal);
                                break;
                            case Code.Shr:
                                if (is64) asm.Sar64ByCl(rVal); else asm.Sar32ByCl(rVal);
                                break;
                            case Code.Shr_Un:
                                if (is64) asm.Shr64ByCl(rVal); else asm.Shr32ByCl(rVal);
                                break;
                        }
                        asm.MovRbpFromR64(evalDisp[depth - 2], rVal);
                        break;
                    }

                case Code.Conv_I1:
                case Code.Conv_U1:
                case Code.Conv_I2:
                case Code.Conv_U2:
                case Code.Conv_I4:
                case Code.Conv_U4:
                case Code.Conv_I8:
                case Code.Conv_U8:
                case Code.Conv_I:
                case Code.Conv_U:
                case Code.Conv_R4:
                case Code.Conv_R8:
                case Code.Conv_R_Un:
                    EmitConversion(asm, code, entry.Stack[depth - 1], evalDisp[depth - 1]);
                    break;

                case Code.Ceq:
                case Code.Cgt:
                case Code.Cgt_Un:
                case Code.Clt:
                case Code.Clt_Un:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        if (IsFloat(lhsKind))
                        {
                            EmitFloatCompare(asm, code, lhsKind, rhsKind, evalDisp[depth - 2], evalDisp[depth - 1]);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8;
                        PickTwoScratchRegs(out var rLhs, out var rRhs);
                        asm.MovR64FromRbp(rLhs, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(rRhs, evalDisp[depth - 1]);
                        if (is64) asm.Cmp64(rLhs, rRhs); else asm.Cmp32(rLhs, rRhs);
                        asm.SetccR8(GetCompareCondition(code), rLhs);
                        asm.MovzxR32R8(rLhs, rLhs);
                        asm.MovRbpFromR64(evalDisp[depth - 2], rLhs);
                        break;
                    }

                case Code.Br:
                case Code.Br_S:
                    asm.Jmp(labels[plan.IndexByInstr[(Instruction)instr.Operand]]);
                    break;

                case Code.Brfalse:
                case Code.Brfalse_S:
                case Code.Brtrue:
                case Code.Brtrue_S:
                    {
                        var is64 = entry.Stack[depth - 1] == NativeStackKind.I8;
                        var r = PickScratchReg();
                        asm.MovR64FromRbp(r, evalDisp[depth - 1]);
                        if (is64) asm.Test64(r, r); else asm.Test32(r, r);
                        var cond = code is Code.Brfalse or Code.Brfalse_S ? X64Cond.E : X64Cond.NE;
                        asm.Jcc(cond, labels[plan.IndexByInstr[(Instruction)instr.Operand]]);
                        break;
                    }

                case Code.Beq:
                case Code.Beq_S:
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                case Code.Bge:
                case Code.Bge_S:
                case Code.Bge_Un:
                case Code.Bge_Un_S:
                case Code.Bgt:
                case Code.Bgt_S:
                case Code.Bgt_Un:
                case Code.Bgt_Un_S:
                case Code.Ble:
                case Code.Ble_S:
                case Code.Ble_Un:
                case Code.Ble_Un_S:
                case Code.Blt:
                case Code.Blt_S:
                case Code.Blt_Un:
                case Code.Blt_Un_S:
                    {
                        var lhsKind = entry.Stack[depth - 2];
                        var rhsKind = entry.Stack[depth - 1];
                        var targetLabel = labels[plan.IndexByInstr[(Instruction)instr.Operand]];
                        if (IsFloat(lhsKind))
                        {
                            EmitFloatBranch(asm, code, lhsKind, rhsKind, evalDisp[depth - 2], evalDisp[depth - 1], targetLabel);
                            break;
                        }
                        var is64 = lhsKind == NativeStackKind.I8;
                        PickTwoScratchRegs(out var rLhs, out var rRhs);
                        asm.MovR64FromRbp(rLhs, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(rRhs, evalDisp[depth - 1]);
                        if (is64) asm.Cmp64(rLhs, rRhs); else asm.Cmp32(rLhs, rRhs);
                        asm.Jcc(GetBranchCondition(code), targetLabel);
                        break;
                    }

                case Code.Switch:
                    {
                        var targets = (Instruction[])instr.Operand;
                        var targetLabels = new int[targets.Length];
                        for (var i = 0; i < targets.Length; i++)
                            targetLabels[i] = labels[plan.IndexByInstr[targets[i]]];
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                        var oddMult = (NextNonZeroInt32() | 1) & 0x7FFFFFFF;
                        var addOff = NextNonZeroInt32();
                        var entryMask = NextNonZeroInt32();
                        asm.EmitSwitchDispatch(targetLabels, labels[idx + 1], oddMult, addOff, entryMask);
                        break;
                    }

                case Code.Ret:
                    if (plan.ReturnType != ElementType.Void)
                    {
                        var retSrcKind = entry.Stack[0];
                        if (plan.ReturnType == ElementType.R4)
                        {
                            if (retSrcKind == NativeStackKind.R8)
                            {
                                asm.MovsdLoad(X64XmmReg.Xmm0, X64Reg.Rbp, evalDisp[0]);
                                asm.Cvtsd2ss(X64XmmReg.Xmm0, X64XmmReg.Xmm0);
                            }
                            else
                            {
                                asm.MovssLoad(X64XmmReg.Xmm0, X64Reg.Rbp, evalDisp[0]);
                            }
                        }
                        else if (plan.ReturnType == ElementType.R8)
                        {
                            if (retSrcKind == NativeStackKind.R4)
                            {
                                asm.MovssLoad(X64XmmReg.Xmm0, X64Reg.Rbp, evalDisp[0]);
                                asm.Cvtss2sd(X64XmmReg.Xmm0, X64XmmReg.Xmm0);
                            }
                            else
                            {
                                asm.MovsdLoad(X64XmmReg.Xmm0, X64Reg.Rbp, evalDisp[0]);
                            }
                        }
                        else
                        {
                            asm.MovR64FromRbp(X64Reg.Rax, evalDisp[0]);
                            NormalizeValueInReg(asm, X64Reg.Rax, plan.ReturnType, canonicalizeBool: true);
                        }
                    }
                    asm.EmitEpilogue();
                    break;
            }
        }

        if (plan.HasDivRem)
        {
            asm.MarkLabel(faultEpilogueLabel);
            if (plan.ReturnType is ElementType.R4 or ElementType.R8)
            {
                asm.Xor32(X64Reg.Rax, X64Reg.Rax);
                asm.MovdToXmm(X64XmmReg.Xmm0, X64Reg.Rax);
            }
            asm.EmitEpilogue();
        }

        return asm.ToArray();
    }

    private static X64XmmReg PickScratchXmm() =>
        ScratchXmmPool[ObfyRandom.GetInt32(ScratchXmmPool.Length)];

    private static void PickTwoScratchXmms(out X64XmmReg x0, out X64XmmReg x1)
    {
        var i0 = ObfyRandom.GetInt32(ScratchXmmPool.Length);
        var i1 = (i0 + 1 + ObfyRandom.GetInt32(ScratchXmmPool.Length - 1)) % ScratchXmmPool.Length;
        x0 = ScratchXmmPool[i0];
        x1 = ScratchXmmPool[i1];
    }

    private static void EmitStoreSlot(
        X64Assembler asm,
        int srcDisp,
        int dstDisp,
        NativeStackKind srcKind,
        ElementType dstType)
    {
        if (dstType == ElementType.R4 && srcKind == NativeStackKind.R8)
        {
            var x = PickScratchXmm();
            asm.MovsdLoad(x, X64Reg.Rbp, srcDisp);
            asm.Cvtsd2ss(x, x);
            asm.MovssStore(X64Reg.Rbp, dstDisp, x);
            return;
        }

        if (dstType == ElementType.R8 && srcKind == NativeStackKind.R4)
        {
            var x = PickScratchXmm();
            asm.MovssLoad(x, X64Reg.Rbp, srcDisp);
            asm.Cvtss2sd(x, x);
            asm.MovsdStore(X64Reg.Rbp, dstDisp, x);
            return;
        }

        var r = PickScratchReg();
        asm.MovR64FromRbp(r, srcDisp);
        NormalizeValueInReg(asm, r, dstType, canonicalizeBool: true);
        asm.MovRbpFromR64(dstDisp, r);
    }

    private static void LoadFloatOperands(
        X64Assembler asm,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsDisp,
        int rhsDisp,
        out X64XmmReg xLhs,
        out X64XmmReg xRhs,
        out bool isDouble)
    {
        isDouble = lhsKind == NativeStackKind.R8 || rhsKind == NativeStackKind.R8;
        PickTwoScratchXmms(out xLhs, out xRhs);

        if (lhsKind == NativeStackKind.R8)
        {
            asm.MovsdLoad(xLhs, X64Reg.Rbp, lhsDisp);
        }
        else
        {
            asm.MovssLoad(xLhs, X64Reg.Rbp, lhsDisp);
            if (isDouble)
                asm.Cvtss2sd(xLhs, xLhs);
        }

        if (rhsKind == NativeStackKind.R8)
        {
            asm.MovsdLoad(xRhs, X64Reg.Rbp, rhsDisp);
        }
        else
        {
            asm.MovssLoad(xRhs, X64Reg.Rbp, rhsDisp);
            if (isDouble)
                asm.Cvtss2sd(xRhs, xRhs);
        }
    }

    private static void EmitFloatBinaryOp(
        X64Assembler asm,
        Code code,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsDisp,
        int rhsDisp)
    {
        LoadFloatOperands(asm, lhsKind, rhsKind, lhsDisp, rhsDisp, out var xLhs, out var xRhs, out var isDouble);
        switch (code)
        {
            case Code.Add:
                if (isDouble) asm.Addsd(xLhs, xRhs); else asm.Addss(xLhs, xRhs);
                break;
            case Code.Sub:
                if (isDouble) asm.Subsd(xLhs, xRhs); else asm.Subss(xLhs, xRhs);
                break;
            case Code.Mul:
                if (isDouble) asm.Mulsd(xLhs, xRhs); else asm.Mulss(xLhs, xRhs);
                break;
            case Code.Div:
                if (isDouble) asm.Divsd(xLhs, xRhs); else asm.Divss(xLhs, xRhs);
                break;
        }

        if (isDouble)
            asm.MovsdStore(X64Reg.Rbp, lhsDisp, xLhs);
        else
            asm.MovssStore(X64Reg.Rbp, lhsDisp, xLhs);
    }

    private static void EmitFloatCompare(
        X64Assembler asm,
        Code code,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsDisp,
        int rhsDisp)
    {
        LoadFloatOperands(asm, lhsKind, rhsKind, lhsDisp, rhsDisp, out var xLhs, out var xRhs, out var isDouble);
        PickTwoScratchRegs(out var rDst, out var rTmp);

        switch (code)
        {
            case Code.Ceq:
                // Equal and ordered: ZF=1 && PF=0
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.SetccR8(X64Cond.E, rDst);
                asm.Setnp(rTmp);
                asm.And32(rDst, rTmp);
                asm.MovzxR32R8(rDst, rDst);
                break;

            case Code.Cgt:
                // lhs > rhs (ordered): CF=0 && ZF=0 -> SETA
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.SetccR8(X64Cond.A, rDst);
                asm.MovzxR32R8(rDst, rDst);
                break;

            case Code.Clt:
                // lhs < rhs (ordered) <=> rhs > lhs (ordered): UCOMIS*(rhs, lhs) + SETA
                if (isDouble) asm.Ucomisd(xRhs, xLhs); else asm.Ucomiss(xRhs, xLhs);
                asm.SetccR8(X64Cond.A, rDst);
                asm.MovzxR32R8(rDst, rDst);
                break;

            case Code.Cgt_Un:
                // lhs > rhs || unordered <=> rhs < lhs || unordered: UCOMIS*(rhs, lhs) + SETB
                if (isDouble) asm.Ucomisd(xRhs, xLhs); else asm.Ucomiss(xRhs, xLhs);
                asm.SetccR8(X64Cond.B, rDst);
                asm.MovzxR32R8(rDst, rDst);
                break;

            case Code.Clt_Un:
                // lhs < rhs || unordered: UCOMIS*(lhs, rhs) + SETB
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.SetccR8(X64Cond.B, rDst);
                asm.MovzxR32R8(rDst, rDst);
                break;
        }

        asm.MovRbpFromR64(lhsDisp, rDst);
    }

    private static void EmitFloatBranch(
        X64Assembler asm,
        Code code,
        NativeStackKind lhsKind,
        NativeStackKind rhsKind,
        int lhsDisp,
        int rhsDisp,
        int targetLabel)
    {
        LoadFloatOperands(asm, lhsKind, rhsKind, lhsDisp, rhsDisp, out var xLhs, out var xRhs, out var isDouble);

        switch (code)
        {
            case Code.Beq:
            case Code.Beq_S:
                {
                    // Branch if ZF=1 && PF=0
                    var skipLabel = asm.DefineLabel();
                    if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                    asm.Jp(skipLabel);
                    asm.Jcc(X64Cond.E, targetLabel);
                    asm.MarkLabel(skipLabel);
                    break;
                }

            case Code.Bne_Un:
            case Code.Bne_Un_S:
                // Branch if PF=1 || ZF=0
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.Jp(targetLabel);
                asm.Jcc(X64Cond.NE, targetLabel);
                break;

            case Code.Bgt:
            case Code.Bgt_S:
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.Jcc(X64Cond.A, targetLabel);
                break;

            case Code.Bge:
            case Code.Bge_S:
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.Jae(targetLabel);
                break;

            case Code.Blt:
            case Code.Blt_S:
                if (isDouble) asm.Ucomisd(xRhs, xLhs); else asm.Ucomiss(xRhs, xLhs);
                asm.Jcc(X64Cond.A, targetLabel);
                break;

            case Code.Ble:
            case Code.Ble_S:
                if (isDouble) asm.Ucomisd(xRhs, xLhs); else asm.Ucomiss(xRhs, xLhs);
                asm.Jae(targetLabel);
                break;

            case Code.Bgt_Un:
            case Code.Bgt_Un_S:
                if (isDouble) asm.Ucomisd(xRhs, xLhs); else asm.Ucomiss(xRhs, xLhs);
                asm.Jcc(X64Cond.B, targetLabel);
                break;

            case Code.Bge_Un:
            case Code.Bge_Un_S:
                if (isDouble) asm.Ucomisd(xRhs, xLhs); else asm.Ucomiss(xRhs, xLhs);
                asm.Jbe(targetLabel);
                break;

            case Code.Blt_Un:
            case Code.Blt_Un_S:
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.Jcc(X64Cond.B, targetLabel);
                break;

            case Code.Ble_Un:
            case Code.Ble_Un_S:
                if (isDouble) asm.Ucomisd(xLhs, xRhs); else asm.Ucomiss(xLhs, xRhs);
                asm.Jbe(targetLabel);
                break;
        }
    }

    private static void EmitConversion(X64Assembler asm, Code code, NativeStackKind srcKind, int slotDisp)
    {
        switch (code)
        {
            case Code.Conv_R4:
                {
                    if (srcKind == NativeStackKind.R4)
                        return;
                    var x = PickScratchXmm();
                    if (srcKind == NativeStackKind.R8)
                    {
                        asm.MovsdLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvtsd2ss(x, x);
                    }
                    else
                    {
                        var r = PickScratchReg();
                        if (srcKind == NativeStackKind.I8)
                        {
                            asm.MovR64FromRbp(r, slotDisp);
                            asm.Cvtsi2ss64(x, r);
                        }
                        else
                        {
                            asm.MovR32FromRbp(r, slotDisp);
                            asm.Cvtsi2ss32(x, r);
                        }
                    }
                    asm.MovssStore(X64Reg.Rbp, slotDisp, x);
                    return;
                }

            case Code.Conv_R8:
                {
                    if (srcKind == NativeStackKind.R8)
                        return;
                    var x = PickScratchXmm();
                    if (srcKind == NativeStackKind.R4)
                    {
                        asm.MovssLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvtss2sd(x, x);
                    }
                    else
                    {
                        var r = PickScratchReg();
                        if (srcKind == NativeStackKind.I8)
                        {
                            asm.MovR64FromRbp(r, slotDisp);
                            asm.Cvtsi2sd64(x, r);
                        }
                        else
                        {
                            asm.MovR32FromRbp(r, slotDisp);
                            asm.Cvtsi2sd32(x, r);
                        }
                    }
                    asm.MovsdStore(X64Reg.Rbp, slotDisp, x);
                    return;
                }

            case Code.Conv_R_Un:
                {
                    var x = PickScratchXmm();
                    if (srcKind == NativeStackKind.I4)
                    {
                        var r = PickScratchReg();
                        asm.MovR32FromRbp(r, slotDisp); // Zero-extends uint32 -> int64
                        asm.Cvtsi2sd64(x, r);
                        asm.MovsdStore(X64Reg.Rbp, slotDisp, x);
                    }
                    else
                    {
                        // Unsigned uint64 -> IEEE-754 double with exact round-to-nearest-even.
                        PickTwoScratchRegs(out var r, out var rTmp);
                        var highBitLabel = asm.DefineLabel();
                        var doneLabel = asm.DefineLabel();
                        asm.MovR64FromRbp(r, slotDisp);
                        asm.CmpR64Imm8(r, 0);
                        asm.Jcc(X64Cond.L, highBitLabel);
                        asm.Cvtsi2sd64(x, r);
                        asm.Jmp(doneLabel);
                        asm.MarkLabel(highBitLabel);
                        asm.MovR64R64(rTmp, r);
                        asm.Shr64Imm8(r, 1);
                        asm.AndR64Imm8(rTmp, 1);
                        asm.Or64(r, rTmp);
                        asm.Cvtsi2sd64(x, r);
                        asm.Addsd(x, x);
                        asm.MarkLabel(doneLabel);
                        asm.MovsdStore(X64Reg.Rbp, slotDisp, x);
                    }
                    return;
                }

            case Code.Conv_I1:
            case Code.Conv_U1:
            case Code.Conv_I2:
            case Code.Conv_U2:
            case Code.Conv_I4:
                {
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.R4)
                    {
                        var x = PickScratchXmm();
                        asm.MovssLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvttss2si32(r, x);
                    }
                    else if (srcKind == NativeStackKind.R8)
                    {
                        var x = PickScratchXmm();
                        asm.MovsdLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvttsd2si32(r, x);
                    }
                    else
                    {
                        asm.MovR64FromRbp(r, slotDisp);
                    }

                    switch (code)
                    {
                        case Code.Conv_I1: asm.MovsxR32R8(r, r); break;
                        case Code.Conv_U1: asm.MovzxR32R8(r, r); break;
                        case Code.Conv_I2: asm.MovsxR32R16(r, r); break;
                        case Code.Conv_U2: asm.MovzxR32R16(r, r); break;
                        case Code.Conv_I4: asm.MovR32R32(r, r); break;
                    }
                    asm.MovRbpFromR64(slotDisp, r);
                    return;
                }

            case Code.Conv_U4:
                {
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.R4)
                    {
                        var x = PickScratchXmm();
                        asm.MovssLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvttss2si64(r, x);
                        asm.MovR32R32(r, r);
                    }
                    else if (srcKind == NativeStackKind.R8)
                    {
                        var x = PickScratchXmm();
                        asm.MovsdLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvttsd2si64(r, x);
                        asm.MovR32R32(r, r);
                    }
                    else
                    {
                        asm.MovR64FromRbp(r, slotDisp);
                        asm.MovR32R32(r, r);
                    }
                    asm.MovRbpFromR64(slotDisp, r);
                    return;
                }

            case Code.Conv_I8:
            case Code.Conv_I:
                {
                    var r = PickScratchReg();
                    if (srcKind == NativeStackKind.R4)
                    {
                        var x = PickScratchXmm();
                        asm.MovssLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvttss2si64(r, x);
                    }
                    else if (srcKind == NativeStackKind.R8)
                    {
                        var x = PickScratchXmm();
                        asm.MovsdLoad(x, X64Reg.Rbp, slotDisp);
                        asm.Cvttsd2si64(r, x);
                    }
                    else
                    {
                        asm.MovR64FromRbp(r, slotDisp);
                        if (srcKind == NativeStackKind.I4)
                            asm.MovsxR64R32(r, r);
                    }
                    asm.MovRbpFromR64(slotDisp, r);
                    return;
                }

            case Code.Conv_U8:
            case Code.Conv_U:
                {
                    if (IsFloat(srcKind))
                    {
                        PickTwoScratchRegs(out var r, out var rTmp);
                        PickTwoScratchXmms(out var xVal, out var xThresh);
                        var geThreshLabel = asm.DefineLabel();
                        var doneLabel = asm.DefineLabel();
                        if (srcKind == NativeStackKind.R4)
                        {
                            asm.MovssLoad(xVal, X64Reg.Rbp, slotDisp);
                            asm.MovR32Imm(rTmp, 0x5F000000); // 2^63 as IEEE-754 float
                            asm.MovdToXmm(xThresh, rTmp);
                            asm.Ucomiss(xVal, xThresh);
                            asm.Jae(geThreshLabel);
                            asm.Cvttss2si64(r, xVal);
                            asm.Jmp(doneLabel);
                            asm.MarkLabel(geThreshLabel);
                            asm.Subss(xVal, xThresh);
                            asm.Cvttss2si64(r, xVal);
                            asm.MovR64Imm(rTmp, long.MinValue);
                            asm.Xor64(r, rTmp);
                            asm.MarkLabel(doneLabel);
                        }
                        else
                        {
                            asm.MovsdLoad(xVal, X64Reg.Rbp, slotDisp);
                            asm.MovR64Imm(rTmp, 0x43E0000000000000L); // 2^63 as IEEE-754 double
                            asm.MovqToXmm(xThresh, rTmp);
                            asm.Ucomisd(xVal, xThresh);
                            asm.Jae(geThreshLabel);
                            asm.Cvttsd2si64(r, xVal);
                            asm.Jmp(doneLabel);
                            asm.MarkLabel(geThreshLabel);
                            asm.Subsd(xVal, xThresh);
                            asm.Cvttsd2si64(r, xVal);
                            asm.MovR64Imm(rTmp, long.MinValue);
                            asm.Xor64(r, rTmp);
                            asm.MarkLabel(doneLabel);
                        }
                        asm.MovRbpFromR64(slotDisp, r);
                    }
                    else
                    {
                        var r = PickScratchReg();
                        asm.MovR64FromRbp(r, slotDisp);
                        if (srcKind == NativeStackKind.I4)
                            asm.MovR32R32(r, r);
                        asm.MovRbpFromR64(slotDisp, r);
                    }
                    return;
                }
        }
    }

    private static int NextNonZeroInt32()
    {
        int value;
        do
        {
            value = BinaryPrimitives.ReadInt32LittleEndian(ObfyRandom.GetBytes(4));
        }
        while (value == 0);
        return value;
    }

    private static long NextNonZeroInt64()
    {
        long value;
        do
        {
            value = BinaryPrimitives.ReadInt64LittleEndian(ObfyRandom.GetBytes(8));
        }
        while (value == 0);
        return value;
    }

    private static X64Reg PickOneFrom(params X64Reg[] regs) =>
        regs[ObfyRandom.GetInt32(regs.Length)];

    private static X64Reg PickScratchReg() =>
        ScratchRegPool[ObfyRandom.GetInt32(ScratchRegPool.Length)];

    private static void PickTwoScratchRegs(out X64Reg r0, out X64Reg r1)
    {
        var i0 = ObfyRandom.GetInt32(ScratchRegPool.Length);
        var i1 = (i0 + 1 + ObfyRandom.GetInt32(ScratchRegPool.Length - 1)) % ScratchRegPool.Length;
        r0 = ScratchRegPool[i0];
        r1 = ScratchRegPool[i1];
    }

    private static void PickFourScratchRegs(out X64Reg r0, out X64Reg r1, out X64Reg r2, out X64Reg r3)
    {
        Span<int> idx = [0, 1, 2, 3, 4, 5, 6];
        for (var i = 0; i < 4; i++)
        {
            var j = i + ObfyRandom.GetInt32(idx.Length - i);
            (idx[i], idx[j]) = (idx[j], idx[i]);
        }
        r0 = ScratchRegPool[idx[0]];
        r1 = ScratchRegPool[idx[1]];
        r2 = ScratchRegPool[idx[2]];
        r3 = ScratchRegPool[idx[3]];
    }

    private static void EmitSplitConst32(X64Assembler asm, X64Reg dst, X64Reg tmp, int imm)
    {
        var k = NextNonZeroInt32();
        switch (ObfyRandom.GetInt32(3))
        {
            case 0:
                // dst = (imm ^ k) ^ k
                asm.MovR32Imm(dst, imm ^ k);
                asm.MovR32Imm(tmp, k);
                asm.Xor32(dst, tmp);
                break;
            case 1:
                // dst = (imm - k) + k
                asm.MovR32Imm(dst, unchecked(imm - k));
                asm.MovR32Imm(tmp, k);
                asm.Add32(dst, tmp);
                break;
            default:
                // dst = (~(~(imm + k))) - k
                asm.MovR32Imm(dst, ~unchecked(imm + k));
                asm.Not32(dst);
                asm.MovR32Imm(tmp, k);
                asm.Sub32(dst, tmp);
                break;
        }
    }

    private static void EmitSplitConst64(X64Assembler asm, X64Reg dst, X64Reg tmp, long imm)
    {
        var k = NextNonZeroInt64();
        switch (ObfyRandom.GetInt32(3))
        {
            case 0:
                asm.MovR64Imm(dst, imm ^ k);
                asm.MovR64Imm(tmp, k);
                asm.Xor64(dst, tmp);
                break;
            case 1:
                asm.MovR64Imm(dst, unchecked(imm - k));
                asm.MovR64Imm(tmp, k);
                asm.Add64(dst, tmp);
                break;
            default:
                asm.MovR64Imm(dst, ~unchecked(imm + k));
                asm.Not64(dst);
                asm.MovR64Imm(tmp, k);
                asm.Sub64(dst, tmp);
                break;
        }
    }

    private static void EmitMbaBinaryOp(
        X64Assembler asm,
        Code code,
        bool is64,
        X64Reg a,
        X64Reg b,
        X64Reg t1,
        X64Reg t2)
    {
        void Mov(X64Reg d, X64Reg s) { if (is64) asm.MovR64R64(d, s); else asm.MovR32R32(d, s); }
        void Add(X64Reg d, X64Reg s) { if (is64) asm.Add64(d, s); else asm.Add32(d, s); }
        void Sub(X64Reg d, X64Reg s) { if (is64) asm.Sub64(d, s); else asm.Sub32(d, s); }
        void And(X64Reg d, X64Reg s) { if (is64) asm.And64(d, s); else asm.And32(d, s); }
        void Or(X64Reg d, X64Reg s) { if (is64) asm.Or64(d, s); else asm.Or32(d, s); }
        void Xor(X64Reg d, X64Reg s) { if (is64) asm.Xor64(d, s); else asm.Xor32(d, s); }
        void Not(X64Reg d) { if (is64) asm.Not64(d); else asm.Not32(d); }

        switch (code)
        {
            case Code.Add:
                switch (ObfyRandom.GetInt32(3))
                {
                    case 0:
                        // (a ^ b) + ((a & b) << 1)
                        Mov(t1, a); Xor(t1, b);
                        Mov(t2, a); And(t2, b); Add(t2, t2);
                        Add(t1, t2);
                        break;
                    case 1:
                        // (a | b) + (a & b)
                        Mov(t1, a); Or(t1, b);
                        Mov(t2, a); And(t2, b);
                        Add(t1, t2);
                        break;
                    default:
                        // ((a | b) << 1) - (a ^ b)
                        Mov(t1, a); Or(t1, b); Add(t1, t1);
                        Mov(t2, a); Xor(t2, b);
                        Sub(t1, t2);
                        break;
                }
                break;

            case Code.Sub:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        // (a ^ b) - ((~a & b) << 1)
                        Mov(t1, a); Xor(t1, b);
                        Mov(t2, a); Not(t2); And(t2, b); Add(t2, t2);
                        Sub(t1, t2);
                        break;
                    default:
                        // (a & ~b) - (~a & b)
                        Mov(t1, b); Not(t1); And(t1, a);
                        Mov(t2, a); Not(t2); And(t2, b);
                        Sub(t1, t2);
                        break;
                }
                break;

            case Code.Xor:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        // (a | b) - (a & b)
                        Mov(t1, a); Or(t1, b);
                        Mov(t2, a); And(t2, b);
                        Sub(t1, t2);
                        break;
                    default:
                        // (a + b) - ((a & b) << 1)
                        Mov(t1, a); Add(t1, b);
                        Mov(t2, a); And(t2, b); Add(t2, t2);
                        Sub(t1, t2);
                        break;
                }
                break;

            case Code.Or:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        // (a ^ b) + (a & b)
                        Mov(t1, a); Xor(t1, b);
                        Mov(t2, a); And(t2, b);
                        Add(t1, t2);
                        break;
                    default:
                        // (a + b) - (a & b)
                        Mov(t1, a); Add(t1, b);
                        Mov(t2, a); And(t2, b);
                        Sub(t1, t2);
                        break;
                }
                break;

            case Code.And:
                switch (ObfyRandom.GetInt32(2))
                {
                    case 0:
                        // (a + b) - (a | b)
                        Mov(t1, a); Add(t1, b);
                        Mov(t2, a); Or(t2, b);
                        Sub(t1, t2);
                        break;
                    default:
                        // (a | b) - (a ^ b)
                        Mov(t1, a); Or(t1, b);
                        Mov(t2, a); Xor(t2, b);
                        Sub(t1, t2);
                        break;
                }
                break;
        }
    }

    private static void EmitDivRemFaultGuards(
        X64Assembler asm,
        Code code,
        bool is64,
        int faultSlotDisp,
        int faultEpilogueLabel)
    {
        var divOkLabel = asm.DefineLabel();
        if (is64) asm.Test64(X64Reg.Rcx, X64Reg.Rcx); else asm.Test32(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.NE, divOkLabel);
        asm.MovR64FromRbp(X64Reg.R10, faultSlotDisp);
        asm.MovDwordPtrR64Imm32(X64Reg.R10, 1);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Jmp(faultEpilogueLabel);
        asm.MarkLabel(divOkLabel);

        if (code is not (Code.Div or Code.Rem))
            return;

        var noOverflowLabel = asm.DefineLabel();
        if (is64)
        {
            asm.CmpR64Imm8(X64Reg.Rcx, -1);
            asm.Jcc(X64Cond.NE, noOverflowLabel);
            asm.MovR64Imm(X64Reg.R10, long.MinValue);
            asm.Cmp64(X64Reg.Rax, X64Reg.R10);
        }
        else
        {
            asm.CmpR32Imm8(X64Reg.Rcx, -1);
            asm.Jcc(X64Cond.NE, noOverflowLabel);
            asm.CmpR32Imm32(X64Reg.Rax, int.MinValue);
        }

        asm.Jcc(X64Cond.NE, noOverflowLabel);
        asm.MovR64FromRbp(X64Reg.R10, faultSlotDisp);
        asm.MovDwordPtrR64Imm32(X64Reg.R10, 2);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Jmp(faultEpilogueLabel);
        asm.MarkLabel(noOverflowLabel);
    }

    private static void EmitDivRemOp(X64Assembler asm, Code code, bool is64)
    {
        switch (code)
        {
            case Code.Div:
                if (is64) { asm.Cqo(); asm.Idiv64(X64Reg.Rcx); }
                else { asm.Cdq(); asm.Idiv32(X64Reg.Rcx); }
                break;
            case Code.Rem:
                if (is64) { asm.Cqo(); asm.Idiv64(X64Reg.Rcx); asm.MovR64R64(X64Reg.Rax, X64Reg.Rdx); }
                else { asm.Cdq(); asm.Idiv32(X64Reg.Rcx); asm.MovR32R32(X64Reg.Rax, X64Reg.Rdx); }
                break;
            case Code.Div_Un:
                asm.Xor32(X64Reg.Rdx, X64Reg.Rdx);
                if (is64) asm.Div64(X64Reg.Rcx); else asm.Div32(X64Reg.Rcx);
                break;
            case Code.Rem_Un:
                asm.Xor32(X64Reg.Rdx, X64Reg.Rdx);
                if (is64) { asm.Div64(X64Reg.Rcx); asm.MovR64R64(X64Reg.Rax, X64Reg.Rdx); }
                else { asm.Div32(X64Reg.Rcx); asm.MovR32R32(X64Reg.Rax, X64Reg.Rdx); }
                break;
        }
    }

    private static void NormalizeValueInReg(X64Assembler asm, X64Reg reg, ElementType type, bool canonicalizeBool)
    {
        switch (type)
        {
            case ElementType.Boolean:
                asm.MovzxR32R8(reg, reg);
                if (canonicalizeBool)
                {
                    asm.Test32(reg, reg);
                    asm.SetccR8(X64Cond.NE, reg);
                }
                break;
            case ElementType.U1:
                asm.MovzxR32R8(reg, reg);
                break;
            case ElementType.I1:
                asm.MovsxR32R8(reg, reg);
                break;
            case ElementType.U2:
            case ElementType.Char:
                asm.MovzxR32R16(reg, reg);
                break;
            case ElementType.I2:
                asm.MovsxR32R16(reg, reg);
                break;
            case ElementType.I4:
            case ElementType.U4:
                asm.MovR32R32(reg, reg);
                break;
        }
    }

    private static X64Cond GetCompareCondition(Code code) => code switch
    {
        Code.Ceq => X64Cond.E,
        Code.Cgt => X64Cond.G,
        Code.Cgt_Un => X64Cond.A,
        Code.Clt => X64Cond.L,
        Code.Clt_Un => X64Cond.B,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };

    private static X64Cond GetBranchCondition(Code code) => code switch
    {
        Code.Beq or Code.Beq_S => X64Cond.E,
        Code.Bne_Un or Code.Bne_Un_S => X64Cond.NE,
        Code.Bge or Code.Bge_S => X64Cond.GE,
        Code.Bge_Un or Code.Bge_Un_S => X64Cond.AE,
        Code.Bgt or Code.Bgt_S => X64Cond.G,
        Code.Bgt_Un or Code.Bgt_Un_S => X64Cond.A,
        Code.Ble or Code.Ble_S => X64Cond.LE,
        Code.Ble_Un or Code.Ble_Un_S => X64Cond.BE,
        Code.Blt or Code.Blt_S => X64Cond.L,
        Code.Blt_Un or Code.Blt_Un_S => X64Cond.B,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };

    internal static bool TryGetArgIndex(Instruction instr, Code code, int paramCount, out int index, out string? error)
    {
        index = code switch
        {
            Code.Ldarg_0 => 0,
            Code.Ldarg_1 => 1,
            Code.Ldarg_2 => 2,
            Code.Ldarg_3 => 3,
            _ => instr.Operand switch
            {
                Parameter p => p.Index,
                byte b => b,
                ushort s => s,
                int i => i,
                _ => -1
            }
        };

        if ((uint)index >= (uint)paramCount)
        {
            error = $"argument index {index} out of range (count {paramCount})";
            return false;
        }

        error = null;
        return true;
    }

    internal static bool TryGetLocalIndex(Instruction instr, Code code, int localCount, out int index, out string? error)
    {
        index = code switch
        {
            Code.Ldloc_0 or Code.Stloc_0 => 0,
            Code.Ldloc_1 or Code.Stloc_1 => 1,
            Code.Ldloc_2 or Code.Stloc_2 => 2,
            Code.Ldloc_3 or Code.Stloc_3 => 3,
            _ => instr.Operand switch
            {
                Local l => l.Index,
                byte b => b,
                ushort s => s,
                int i => i,
                _ => -1
            }
        };

        if ((uint)index >= (uint)localCount)
        {
            error = $"local index {index} out of range (count {localCount})";
            return false;
        }

        error = null;
        return true;
    }

    internal static bool TryGetPrimitiveType(
        TypeSig? sig,
        bool allowVoid,
        out ElementType elementType) =>
        TryGetPrimitiveType(sig, allowVoid, allowPointer: false, allowByRef: false, out elementType);

    internal static bool TryGetPrimitiveType(
        TypeSig? sig,
        bool allowVoid,
        bool allowPointer,
        bool allowByRef,
        out ElementType elementType)
    {
        elementType = ElementType.End;
        var unwrapped = sig?.RemovePinnedAndModifiers();
        if (unwrapped is PtrSig ptr)
        {
            if (!allowPointer)
                return false;
            var inner = ptr.Next?.RemovePinnedAndModifiers();
            if (inner is CorLibTypeSig ptrCorlib &&
                (ptrCorlib.ElementType == ElementType.Void || TryGetPrimitiveType(ptrCorlib, allowVoid: false, out _)))
            {
                elementType = ElementType.I;
                return true;
            }
            return false;
        }

        if (unwrapped is ByRefSig byRef)
        {
            if (!allowByRef)
                return false;
            var inner = byRef.Next?.RemovePinnedAndModifiers();
            if (inner is CorLibTypeSig refCorlib && TryGetPrimitiveType(refCorlib, allowVoid: false, out _))
            {
                elementType = ElementType.I;
                return true;
            }
            return false;
        }

        if (unwrapped is not CorLibTypeSig corlib)
            return false;

        var et = corlib.ElementType;
        if (et == ElementType.Void)
        {
            if (!allowVoid)
                return false;
            elementType = et;
            return true;
        }

        switch (et)
        {
            case ElementType.Boolean:
            case ElementType.I1:
            case ElementType.U1:
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.Char:
            case ElementType.I4:
            case ElementType.U4:
            case ElementType.I8:
            case ElementType.U8:
            case ElementType.I:
            case ElementType.U:
            case ElementType.R4:
            case ElementType.R8:
                elementType = et;
                return true;
            default:
                return false;
        }
    }

    internal static bool IsFloat(NativeStackKind kind) =>
        kind is NativeStackKind.R4 or NativeStackKind.R8;

    internal static NativeStackKind ToStackKind(ElementType elementType) => elementType switch
    {
        ElementType.R4 => NativeStackKind.R4,
        ElementType.R8 => NativeStackKind.R8,
        ElementType.I8 or ElementType.U8 or ElementType.I or ElementType.U => NativeStackKind.I8,
        _ => NativeStackKind.I4
    };

    private static bool HasGenericDeclaringType(TypeDef? declaringType)
    {
        for (var current = declaringType; current is not null; current = current.DeclaringType)
        {
            if (current.HasGenericParameters)
                return true;
        }

        return false;
    }

    private static bool IsAllowedOpcode(Code code) => code switch
    {
        Code.Nop => true,
        Code.Ldarg or Code.Ldarg_S or Code.Ldarg_0 or Code.Ldarg_1 or Code.Ldarg_2 or Code.Ldarg_3 => true,
        Code.Starg or Code.Starg_S => true,
        Code.Ldloc or Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3 => true,
        Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3 => true,
        Code.Ldarga or Code.Ldarga_S or Code.Ldloca or Code.Ldloca_S => true,
        Code.Ldind_I1 or Code.Ldind_U1 or Code.Ldind_I2 or Code.Ldind_U2 or
            Code.Ldind_I4 or Code.Ldind_U4 or Code.Ldind_I8 or Code.Ldind_I or
            Code.Ldind_R4 or Code.Ldind_R8 => true,
        Code.Stind_I1 or Code.Stind_I2 or Code.Stind_I4 or Code.Stind_I8 or Code.Stind_I or
            Code.Stind_R4 or Code.Stind_R8 => true,
        Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_M1 or
            Code.Ldc_I4_0 or Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or
            Code.Ldc_I4_5 or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8 => true,
        Code.Ldc_I8 or Code.Ldc_R4 or Code.Ldc_R8 => true,
        Code.Dup or Code.Pop => true,
        Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Div_Un or Code.Rem or Code.Rem_Un => true,
        Code.And or Code.Or or Code.Xor or Code.Not or Code.Neg => true,
        Code.Shl or Code.Shr or Code.Shr_Un => true,
        Code.Conv_I1 or Code.Conv_U1 or Code.Conv_I2 or Code.Conv_U2 or
            Code.Conv_I4 or Code.Conv_U4 or Code.Conv_I8 or Code.Conv_U8 or
            Code.Conv_I or Code.Conv_U or
            Code.Conv_R4 or Code.Conv_R8 or Code.Conv_R_Un => true,
        Code.Ceq or Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un => true,
        Code.Br or Code.Br_S or Code.Brfalse or Code.Brfalse_S or Code.Brtrue or Code.Brtrue_S => true,
        Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S or
            Code.Bge or Code.Bge_S or Code.Bge_Un or Code.Bge_Un_S or
            Code.Bgt or Code.Bgt_S or Code.Bgt_Un or Code.Bgt_Un_S or
            Code.Ble or Code.Ble_S or Code.Ble_Un or Code.Ble_Un_S or
            Code.Blt or Code.Blt_S or Code.Blt_Un or Code.Blt_Un_S => true,
        Code.Switch => true,
        Code.Ret => true,
        _ => false
    };

    private static bool Fail(string reason, out string? skipReason)
    {
        skipReason = reason;
        return false;
    }
}
