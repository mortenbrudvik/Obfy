using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.NativeOffload;

internal enum NativeAbi
{
    Win64,
    SysVAmd64
}

/// <summary>
/// Pure-C# ahead-of-time IL-to-x86-64 compiler for pure static primitive integer/boolean/native-int
/// leaf methods. Verifies stack heights and ECMA-335 <c>I4</c>/<c>I8</c> operand types statically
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

    private enum StackKind : byte
    {
        I4,
        I8
    }

    private sealed class FrameState
    {
        public StackKind[] Stack { get; }
        public int Depth => Stack.Length;

        public FrameState(StackKind[] stack) => Stack = stack;

        public bool Matches(FrameState other)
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

    private sealed record VerifiedPlan(
        Instruction[] Instructions,
        Dictionary<Instruction, int> IndexByInstr,
        FrameState[] EntryStates,
        ElementType[] ParamTypes,
        ElementType[] LocalTypes,
        ElementType ReturnType,
        int MaxStack,
        bool HasDivRem);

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

    private static bool TryVerify(
        MethodDef method,
        ModuleDef module,
        out VerifiedPlan? plan,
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

        if (!TryGetPrimitiveType(method.MethodSig.RetType, allowVoid: true, out var retType))
            return Fail($"unsupported return type '{method.MethodSig.RetType}'", out skipReason);

        var paramTypes = new ElementType[method.Parameters.Count];
        for (var i = 0; i < method.Parameters.Count; i++)
        {
            var pType = method.Parameters[i].Type;
            if (!TryGetPrimitiveType(pType, allowVoid: false, out paramTypes[i]))
                return Fail($"unsupported parameter type '{pType}'", out skipReason);
        }

        var localTypes = new ElementType[method.Body.Variables.Count];
        for (var i = 0; i < method.Body.Variables.Count; i++)
        {
            var lType = method.Body.Variables[i].Type;
            if (!TryGetPrimitiveType(lType, allowVoid: false, out localTypes[i]))
                return Fail($"unsupported local variable type '{lType}'", out skipReason);
        }

        var instructions = method.Body.Instructions.ToArray();
        var indexByInstr = new Dictionary<Instruction, int>(instructions.Length);
        var hasDivRem = false;
        for (var i = 0; i < instructions.Length; i++)
        {
            indexByInstr[instructions[i]] = i;
            var opCode = instructions[i].OpCode.Code;
            if (!IsAllowedOpcode(opCode))
                return Fail($"unsupported opcode '{instructions[i].OpCode}'", out skipReason);
            if (opCode is Code.Div or Code.Rem or Code.Div_Un or Code.Rem_Un)
                hasDivRem = true;
        }

        if (hasDivRem && method.Parameters.Count > MaxDivRemParameters)
            return Fail($"more than {MaxDivRemParameters} parameters with div/rem fault output", out skipReason);

        var entryStates = new FrameState?[instructions.Length];
        var worklist = new Queue<int>();
        entryStates[0] = new FrameState([]);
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

        var finalized = new FrameState[instructions.Length];
        for (var i = 0; i < instructions.Length; i++)
        {
            if (entryStates[i] is null)
                return Fail("contains unreachable IL instructions", out skipReason);
            finalized[i] = entryStates[i]!;
        }

        var totalParams = paramTypes.Length + (hasDivRem ? 1 : 0);
        var usedBytes = ((long)totalParams + localTypes.Length + maxStack) * 8L;
        var alignedFrameSize = (usedBytes + 15L) & ~15L;
        if (alignedFrameSize > MaxFrameSize)
            return Fail("stack frame exceeds 4096-byte leaf limit", out skipReason);

        plan = new VerifiedPlan(instructions, indexByInstr, finalized, paramTypes, localTypes, retType, maxStack, hasDivRem);
        skipReason = null;
        return true;
    }

    private static bool MergeState(
        FrameState?[] entryStates,
        Queue<int> worklist,
        int targetIdx,
        FrameState incoming,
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
        FrameState state,
        ElementType[] paramTypes,
        ElementType[] localTypes,
        ElementType retType,
        out bool fallthrough,
        out int[]? branchTargets,
        out FrameState? nextState,
        out string? error)
    {
        fallthrough = true;
        branchTargets = null;
        nextState = null;
        error = null;

        var stack = new List<StackKind>(state.Stack);
        var code = instr.OpCode.Code;

        bool Pop(out StackKind kind, out string? popErr)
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
                    if (valKind != expected)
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
                    if (valKind != expected)
                    {
                        error = $"stloc type mismatch at IL index {idx} ({valKind} -> {expected})";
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
                stack.Add(StackKind.I4);
                break;

            case Code.Ldc_I8:
                stack.Add(StackKind.I8);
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
            case Code.Div_Un:
            case Code.Rem:
            case Code.Rem_Un:
            case Code.And:
            case Code.Or:
            case Code.Xor:
                {
                    if (!Pop(out var rhs, out error) || !Pop(out var lhs, out error))
                        return false;
                    if (lhs != rhs)
                    {
                        error = $"mixed I4/I8 operand types at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    stack.Add(lhs);
                    break;
                }

            case Code.Neg:
            case Code.Not:
                if (!Pop(out var unaryKind, out error))
                    return false;
                stack.Add(unaryKind);
                break;

            case Code.Shl:
            case Code.Shr:
            case Code.Shr_Un:
                {
                    if (!Pop(out var shiftKind, out error) || !Pop(out var valKind, out error))
                        return false;
                    if (shiftKind != StackKind.I4)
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
                stack.Add(StackKind.I4);
                break;

            case Code.Conv_I8:
            case Code.Conv_U8:
            case Code.Conv_I:
            case Code.Conv_U:
                if (!Pop(out _, out error))
                    return false;
                stack.Add(StackKind.I8);
                break;

            case Code.Ceq:
            case Code.Cgt:
            case Code.Cgt_Un:
            case Code.Clt:
            case Code.Clt_Un:
                {
                    if (!Pop(out var rhs, out error) || !Pop(out var lhs, out error))
                        return false;
                    if (lhs != rhs)
                    {
                        error = $"mixed I4/I8 comparison at {instr.OpCode} (IL index {idx})";
                        return false;
                    }
                    stack.Add(StackKind.I4);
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
                    if (!Pop(out _, out error))
                        return false;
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
                    if (lhs != rhs)
                    {
                        error = $"mixed I4/I8 branch comparison at {instr.OpCode} (IL index {idx})";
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
                    if (indexKind != StackKind.I4)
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
                        if (stack[0] != expected)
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

        nextState = new FrameState(stack.ToArray());
        return true;
    }

    private static byte[] Emit(VerifiedPlan plan, NativeAbi abi)
    {
        var asm = new X64Assembler();
        var paramCount = plan.ParamTypes.Length;
        var totalParamCount = paramCount + (plan.HasDivRem ? 1 : 0);
        var localCount = plan.LocalTypes.Length;
        var maxStack = plan.MaxStack;

        var paramDisp = new int[totalParamCount];
        var localDisp = new int[localCount];
        var evalDisp = new int[maxStack];

        var nextSlot = 8;
        for (var i = 0; i < totalParamCount; i++)
        {
            paramDisp[i] = -nextSlot;
            nextSlot += 8;
        }

        var faultSlotDisp = plan.HasDivRem ? paramDisp[paramCount] : 0;

        for (var i = 0; i < localCount; i++)
        {
            localDisp[i] = -nextSlot;
            nextSlot += 8;
        }

        for (var i = 0; i < maxStack; i++)
        {
            evalDisp[i] = -nextSlot;
            nextSlot += 8;
        }

        var usedBytes = nextSlot - 8;
        var frameSize = (usedBytes + 15) & ~15;

        asm.EmitPrologue(frameSize);

        // Save register parameters first to avoid clobbering any incoming register (especially RDI/RSI on SysV).
        var argRegs = abi == NativeAbi.Win64 ? Win64ArgRegs : SysVArgRegs;
        var regArgCount = Math.Min(totalParamCount, argRegs.Length);
        for (var i = 0; i < regArgCount; i++)
            asm.MovRbpFromR64(paramDisp[i], argRegs[i]);

        var stackArgBase = abi == NativeAbi.Win64 ? 0x30 : 0x10;
        for (var i = regArgCount; i < totalParamCount; i++)
        {
            var callerDisp = stackArgBase + (i - regArgCount) * 8;
            asm.MovR64FromRbp(X64Reg.Rax, callerDisp);
            asm.MovRbpFromR64(paramDisp[i], X64Reg.Rax);
        }

        var faultEpilogueLabel = plan.HasDivRem ? asm.DefineLabel() : -1;

        // Normalize sub-32-bit incoming parameters once in their frame slots.
        for (var i = 0; i < paramCount; i++)
        {
            var pType = plan.ParamTypes[i];
            if (pType is ElementType.I8 or ElementType.U8 or ElementType.I or ElementType.U)
                continue;

            asm.MovR64FromRbp(X64Reg.Rax, paramDisp[i]);
            NormalizeValueInRax(asm, pType, canonicalizeBool: true);
            asm.MovRbpFromR64(paramDisp[i], X64Reg.Rax);
        }

        // Zero-initialize all locals (.locals init semantics).
        if (localCount > 0)
        {
            asm.Xor32(X64Reg.Rax, X64Reg.Rax);
            for (var i = 0; i < localCount; i++)
                asm.MovRbpFromR64(localDisp[i], X64Reg.Rax);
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
                        asm.MovR64FromRbp(X64Reg.Rax, paramDisp[argIdx]);
                        NormalizeValueInRax(asm, plan.ParamTypes[argIdx], canonicalizeBool: false);
                        asm.MovRbpFromR64(evalDisp[depth], X64Reg.Rax);
                        break;
                    }

                case Code.Starg:
                case Code.Starg_S:
                    {
                        TryGetArgIndex(instr, code, paramCount, out var argIdx, out _);
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                        NormalizeValueInRax(asm, plan.ParamTypes[argIdx], canonicalizeBool: true);
                        asm.MovRbpFromR64(paramDisp[argIdx], X64Reg.Rax);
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
                        asm.MovR64FromRbp(X64Reg.Rax, localDisp[locIdx]);
                        NormalizeValueInRax(asm, plan.LocalTypes[locIdx], canonicalizeBool: false);
                        asm.MovRbpFromR64(evalDisp[depth], X64Reg.Rax);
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
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                        NormalizeValueInRax(asm, plan.LocalTypes[locIdx], canonicalizeBool: true);
                        asm.MovRbpFromR64(localDisp[locIdx], X64Reg.Rax);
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
                    asm.MovR32Imm(X64Reg.Rax, instr.GetLdcI4Value());
                    asm.MovRbpFromR64(evalDisp[depth], X64Reg.Rax);
                    break;

                case Code.Ldc_I8:
                    asm.MovR64Imm(X64Reg.Rax, (long)instr.Operand);
                    asm.MovRbpFromR64(evalDisp[depth], X64Reg.Rax);
                    break;

                case Code.Dup:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    asm.MovRbpFromR64(evalDisp[depth], X64Reg.Rax);
                    break;

                case Code.Pop:
                    break;

                case Code.Add:
                case Code.Sub:
                case Code.Mul:
                case Code.Div:
                case Code.Div_Un:
                case Code.Rem:
                case Code.Rem_Un:
                case Code.And:
                case Code.Or:
                case Code.Xor:
                    {
                        var is64 = entry.Stack[depth - 2] == StackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(X64Reg.Rcx, evalDisp[depth - 1]);
                        if (code is Code.Div or Code.Rem or Code.Div_Un or Code.Rem_Un)
                            EmitDivRemFaultGuards(asm, code, is64, faultSlotDisp, faultEpilogueLabel);
                        EmitBinaryOp(asm, code, is64);
                        asm.MovRbpFromR64(evalDisp[depth - 2], X64Reg.Rax);
                        break;
                    }

                case Code.Neg:
                    {
                        var is64 = entry.Stack[depth - 1] == StackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                        if (is64) asm.Neg64(X64Reg.Rax); else asm.Neg32(X64Reg.Rax);
                        asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                        break;
                    }

                case Code.Not:
                    {
                        var is64 = entry.Stack[depth - 1] == StackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                        if (is64) asm.Not64(X64Reg.Rax); else asm.Not32(X64Reg.Rax);
                        asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                        break;
                    }

                case Code.Shl:
                case Code.Shr:
                case Code.Shr_Un:
                    {
                        var is64 = entry.Stack[depth - 2] == StackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(X64Reg.Rcx, evalDisp[depth - 1]);
                        switch (code)
                        {
                            case Code.Shl:
                                if (is64) asm.Shl64ByCl(X64Reg.Rax); else asm.Shl32ByCl(X64Reg.Rax);
                                break;
                            case Code.Shr:
                                if (is64) asm.Sar64ByCl(X64Reg.Rax); else asm.Sar32ByCl(X64Reg.Rax);
                                break;
                            case Code.Shr_Un:
                                if (is64) asm.Shr64ByCl(X64Reg.Rax); else asm.Shr32ByCl(X64Reg.Rax);
                                break;
                        }
                        asm.MovRbpFromR64(evalDisp[depth - 2], X64Reg.Rax);
                        break;
                    }

                case Code.Conv_I1:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    asm.MovsxR32R8(X64Reg.Rax, X64Reg.Rax);
                    asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                    break;

                case Code.Conv_U1:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    asm.MovzxR32R8(X64Reg.Rax, X64Reg.Rax);
                    asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                    break;

                case Code.Conv_I2:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    asm.MovsxR32R16(X64Reg.Rax, X64Reg.Rax);
                    asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                    break;

                case Code.Conv_U2:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    asm.MovzxR32R16(X64Reg.Rax, X64Reg.Rax);
                    asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                    break;

                case Code.Conv_I4:
                case Code.Conv_U4:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    asm.MovR32R32(X64Reg.Rax, X64Reg.Rax);
                    asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                    break;

                case Code.Conv_I8:
                case Code.Conv_I:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    if (entry.Stack[depth - 1] == StackKind.I4)
                        asm.MovsxR64R32(X64Reg.Rax, X64Reg.Rax);
                    asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                    break;

                case Code.Conv_U8:
                case Code.Conv_U:
                    asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                    if (entry.Stack[depth - 1] == StackKind.I4)
                        asm.MovR32R32(X64Reg.Rax, X64Reg.Rax);
                    asm.MovRbpFromR64(evalDisp[depth - 1], X64Reg.Rax);
                    break;

                case Code.Ceq:
                case Code.Cgt:
                case Code.Cgt_Un:
                case Code.Clt:
                case Code.Clt_Un:
                    {
                        var is64 = entry.Stack[depth - 2] == StackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(X64Reg.Rcx, evalDisp[depth - 1]);
                        if (is64) asm.Cmp64(X64Reg.Rax, X64Reg.Rcx); else asm.Cmp32(X64Reg.Rax, X64Reg.Rcx);
                        asm.SetccAl(GetCompareCondition(code));
                        asm.MovzxEaxAl();
                        asm.MovRbpFromR64(evalDisp[depth - 2], X64Reg.Rax);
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
                        var is64 = entry.Stack[depth - 1] == StackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                        if (is64) asm.Test64(X64Reg.Rax, X64Reg.Rax); else asm.Test32(X64Reg.Rax, X64Reg.Rax);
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
                        var is64 = entry.Stack[depth - 2] == StackKind.I8;
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 2]);
                        asm.MovR64FromRbp(X64Reg.Rcx, evalDisp[depth - 1]);
                        if (is64) asm.Cmp64(X64Reg.Rax, X64Reg.Rcx); else asm.Cmp32(X64Reg.Rax, X64Reg.Rcx);
                        asm.Jcc(GetBranchCondition(code), labels[plan.IndexByInstr[(Instruction)instr.Operand]]);
                        break;
                    }

                case Code.Switch:
                    {
                        var targets = (Instruction[])instr.Operand;
                        var targetLabels = new int[targets.Length];
                        for (var i = 0; i < targets.Length; i++)
                            targetLabels[i] = labels[plan.IndexByInstr[targets[i]]];
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[depth - 1]);
                        asm.EmitSwitchDispatch(targetLabels, labels[idx + 1]);
                        break;
                    }

                case Code.Ret:
                    if (plan.ReturnType != ElementType.Void)
                    {
                        asm.MovR64FromRbp(X64Reg.Rax, evalDisp[0]);
                        NormalizeValueInRax(asm, plan.ReturnType, canonicalizeBool: true);
                    }
                    asm.EmitEpilogue();
                    break;
            }
        }

        if (plan.HasDivRem)
        {
            asm.MarkLabel(faultEpilogueLabel);
            asm.EmitEpilogue();
        }

        return asm.ToArray();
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

    private static void EmitBinaryOp(X64Assembler asm, Code code, bool is64)
    {
        switch (code)
        {
            case Code.Add:
                if (is64) asm.Add64(X64Reg.Rax, X64Reg.Rcx); else asm.Add32(X64Reg.Rax, X64Reg.Rcx);
                break;
            case Code.Sub:
                if (is64) asm.Sub64(X64Reg.Rax, X64Reg.Rcx); else asm.Sub32(X64Reg.Rax, X64Reg.Rcx);
                break;
            case Code.Mul:
                if (is64) asm.Imul64(X64Reg.Rax, X64Reg.Rcx); else asm.Imul32(X64Reg.Rax, X64Reg.Rcx);
                break;
            case Code.And:
                if (is64) asm.And64(X64Reg.Rax, X64Reg.Rcx); else asm.And32(X64Reg.Rax, X64Reg.Rcx);
                break;
            case Code.Or:
                if (is64) asm.Or64(X64Reg.Rax, X64Reg.Rcx); else asm.Or32(X64Reg.Rax, X64Reg.Rcx);
                break;
            case Code.Xor:
                if (is64) asm.Xor64(X64Reg.Rax, X64Reg.Rcx); else asm.Xor32(X64Reg.Rax, X64Reg.Rcx);
                break;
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

    private static void NormalizeValueInRax(X64Assembler asm, ElementType type, bool canonicalizeBool)
    {
        switch (type)
        {
            case ElementType.Boolean:
                asm.MovzxR32R8(X64Reg.Rax, X64Reg.Rax);
                if (canonicalizeBool)
                {
                    asm.Test32(X64Reg.Rax, X64Reg.Rax);
                    asm.SetccAl(X64Cond.NE);
                }
                break;
            case ElementType.U1:
                asm.MovzxR32R8(X64Reg.Rax, X64Reg.Rax);
                break;
            case ElementType.I1:
                asm.MovsxR32R8(X64Reg.Rax, X64Reg.Rax);
                break;
            case ElementType.U2:
            case ElementType.Char:
                asm.MovzxR32R16(X64Reg.Rax, X64Reg.Rax);
                break;
            case ElementType.I2:
                asm.MovsxR32R16(X64Reg.Rax, X64Reg.Rax);
                break;
            case ElementType.I4:
            case ElementType.U4:
                asm.MovR32R32(X64Reg.Rax, X64Reg.Rax);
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

    private static bool TryGetArgIndex(Instruction instr, Code code, int paramCount, out int index, out string? error)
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

    private static bool TryGetLocalIndex(Instruction instr, Code code, int localCount, out int index, out string? error)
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

    private static bool TryGetPrimitiveType(TypeSig? sig, bool allowVoid, out ElementType elementType)
    {
        elementType = ElementType.End;
        if (sig is not CorLibTypeSig corlib)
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
                elementType = et;
                return true;
            default:
                return false;
        }
    }

    private static StackKind ToStackKind(ElementType elementType) => elementType switch
    {
        ElementType.I8 or ElementType.U8 or ElementType.I or ElementType.U => StackKind.I8,
        _ => StackKind.I4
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
        Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_M1 or
            Code.Ldc_I4_0 or Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or
            Code.Ldc_I4_5 or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8 => true,
        Code.Ldc_I8 => true,
        Code.Dup or Code.Pop => true,
        Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Div_Un or Code.Rem or Code.Rem_Un => true,
        Code.And or Code.Or or Code.Xor or Code.Not or Code.Neg => true,
        Code.Shl or Code.Shr or Code.Shr_Un => true,
        Code.Conv_I1 or Code.Conv_U1 or Code.Conv_I2 or Code.Conv_U2 or
            Code.Conv_I4 or Code.Conv_U4 or Code.Conv_I8 or Code.Conv_U8 or
            Code.Conv_I or Code.Conv_U => true,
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
