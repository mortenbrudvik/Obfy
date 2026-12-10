using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.Utilities;

/// <summary>
/// Switch-dispatches a method's basic blocks. Requires empty evaluation stack at every block entry
/// (verifiable IL merge points) and no exception handlers.
/// </summary>
internal static class ControlFlowFlattener
{
    internal enum BlockExitKind
    {
        Fallthrough,
        ReturnOrThrow,
        Branch,
        CondBranch
    }

    internal readonly record struct BlockExit(
        BlockExitKind Kind,
        int TargetBlock = -1,
        int FallthroughBlock = -1,
        OpCode? CondBranchOpCode = null,
        Instruction? TerminalInstruction = null);

    public static bool Flatten(MethodDef method, Random random, int startIndex = 0)
    {
        var body = method.Body;
        if (body == null || (startIndex == 0 && body.HasExceptionHandlers))
            return false;

        var instructions = body.Instructions;
        if (startIndex < 0 || startIndex >= instructions.Count || instructions.Count - startIndex < 8)
            return false;

        for (var i = startIndex; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode.Code is Code.Jmp or Code.Leave or Code.Leave_S or Code.Endfilter or Code.Endfinally)
                return false;
        }

        var depthBefore = ComputeDepthBefore(method);
        if (depthBefore == null || depthBefore[startIndex] != 0)
            return false;

        var leaders = CollectLeaders(instructions, startIndex);
        var leaderList = leaders.ToList();
        if (leaderList.Count < 2)
            return false;

        var blocks = new List<(int Start, int End)>();
        for (var i = 0; i < leaderList.Count; i++)
        {
            var start = leaderList[i];
            var end = i + 1 < leaderList.Count ? leaderList[i + 1] : instructions.Count;
            if (end <= start)
                return false;
            blocks.Add((start, end));
        }

        foreach (var (start, end) in blocks)
        {
            if (depthBefore[start] != 0)
                return false;
            if (ObfuscatorHelpers.IsPrefix(instructions[end - 1]))
                return false;
            if (end < instructions.Count &&
                (IsTailCallReturnBoundary(instructions, end) || HasTailPrefixBefore(instructions, end - 1)))
            {
                return false;
            }
        }

        for (var b = 0; b < blocks.Count; b++)
        {
            var last = instructions[blocks[b].End - 1];
            if (last.OpCode == OpCodes.Switch || last.Operand is IList<Instruction>)
                return false;
        }

        var instrToBlock = new Dictionary<Instruction, int>();
        for (var b = 0; b < blocks.Count; b++)
        {
            for (var i = blocks[b].Start; i < blocks[b].End; i++)
                instrToBlock[instructions[i]] = b;
        }

        // Validate every block exit and branch target before mutating body.Variables or InitLocals.
        var blockBodies = new List<List<Instruction>>(blocks.Count);
        var exits = new List<BlockExit>(blocks.Count);
        for (var b = 0; b < blocks.Count; b++)
        {
            var (start, end) = blocks[b];
            var last = instructions[end - 1];
            var flow = last.OpCode.FlowControl;
            var copyEnd = flow is FlowControl.Branch or FlowControl.Cond_Branch ? end - 1 : end;

            var blockBody = new List<Instruction>(copyEnd - start);
            for (var i = start; i < copyEnd; i++)
                blockBody.Add(instructions[i]);
            blockBodies.Add(blockBody);

            if (flow is FlowControl.Return or FlowControl.Throw)
            {
                exits.Add(new BlockExit(
                    BlockExitKind.ReturnOrThrow,
                    TerminalInstruction: copyEnd != end ? last : null));
            }
            else if (flow == FlowControl.Branch)
            {
                if (last.Operand is not Instruction target || !instrToBlock.TryGetValue(target, out var tb))
                    return false;
                exits.Add(new BlockExit(BlockExitKind.Branch, TargetBlock: tb));
            }
            else if (flow == FlowControl.Cond_Branch)
            {
                if (last.Operand is not Instruction condTarget ||
                    !instrToBlock.TryGetValue(condTarget, out var tb) ||
                    b + 1 >= blocks.Count)
                {
                    return false;
                }

                exits.Add(new BlockExit(
                    BlockExitKind.CondBranch,
                    TargetBlock: tb,
                    FallthroughBlock: b + 1,
                    CondBranchOpCode: last.OpCode));
            }
            else if (b + 1 < blocks.Count)
            {
                exits.Add(new BlockExit(BlockExitKind.Fallthrough, TargetBlock: b + 1));
            }
            else if (last.OpCode != OpCodes.Ret)
            {
                exits.Add(new BlockExit(
                    BlockExitKind.ReturnOrThrow,
                    TerminalInstruction: Instruction.Create(OpCodes.Ret)));
            }
            else
            {
                exits.Add(new BlockExit(BlockExitKind.ReturnOrThrow));
            }
        }

        return FlattenPreparedBlocks(method, blockBodies, exits, random, startIndex);
    }

    internal static bool TryGetLeadingEhPreambleEnd(MethodDef method, out int startIndex)
    {
        startIndex = 0;
        var body = method.Body;
        if (body == null)
            return false;
        if (!body.HasExceptionHandlers)
            return true;

        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return false;

        var indexOf = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
            indexOf[instructions[i]] = i;

        var maxEhEnd = 0;
        foreach (var eh in body.ExceptionHandlers)
        {
            if (eh.TryStart == null || eh.TryEnd == null || eh.HandlerStart == null || eh.HandlerEnd == null)
                return false;
            if (!indexOf.TryGetValue(eh.TryStart, out var tryStart) ||
                !indexOf.TryGetValue(eh.TryEnd, out var tryEnd) ||
                !indexOf.TryGetValue(eh.HandlerStart, out var handlerStart) ||
                !indexOf.TryGetValue(eh.HandlerEnd, out var handlerEnd))
            {
                return false;
            }

            if (eh.FilterStart != null)
            {
                if (!indexOf.TryGetValue(eh.FilterStart, out var filterIdx))
                    return false;
                maxEhEnd = Math.Max(maxEhEnd, filterIdx);
            }

            maxEhEnd = Math.Max(maxEhEnd, Math.Max(Math.Max(tryStart, tryEnd), Math.Max(handlerStart, handlerEnd)));
        }

        if (maxEhEnd <= 0 || maxEhEnd >= instructions.Count)
            return false;

        if (ObfuscatorHelpers.IsPrefix(instructions[maxEhEnd - 1]))
            return false;

        // Preamble instructions may target within [0..maxEhEnd] (such as Leave to originalStart at maxEhEnd),
        // never past maxEhEnd.
        for (var i = 0; i < maxEhEnd; i++)
        {
            var instr = instructions[i];
            if (instr.Operand is Instruction target)
            {
                if (!indexOf.TryGetValue(target, out var targetIdx) || targetIdx > maxEhEnd)
                    return false;
            }
            else if (instr.Operand is IList<Instruction> targets)
            {
                foreach (var t in targets)
                {
                    if (t == null || !indexOf.TryGetValue(t, out var targetIdx) || targetIdx > maxEhEnd)
                        return false;
                }
            }
        }

        // Suffix [maxEhEnd..Count) must stay strictly outside the preamble and free of EH opcodes.
        for (var i = maxEhEnd; i < instructions.Count; i++)
        {
            var instr = instructions[i];
            if (instr.OpCode.Code is Code.Jmp or Code.Leave or Code.Leave_S or Code.Endfilter or Code.Endfinally)
                return false;
            if (instr.Operand is Instruction target)
            {
                if (!indexOf.TryGetValue(target, out var targetIdx) || targetIdx < maxEhEnd)
                    return false;
            }
            else if (instr.Operand is IList<Instruction> targets)
            {
                foreach (var t in targets)
                {
                    if (t == null || !indexOf.TryGetValue(t, out var targetIdx) || targetIdx < maxEhEnd)
                        return false;
                }
            }
        }

        var depthBefore = ComputeDepthBefore(method);
        if (depthBefore == null || depthBefore[maxEhEnd] != 0)
            return false;

        startIndex = maxEhEnd;
        return true;
    }

    /// <summary>
    /// Rewrites a method's prepared blocks into a shuffled <see cref="OpCodes.Switch"/> dispatcher
    /// with masked slot indices, XOR-delta state transitions, and bogus trap arms.
    /// </summary>
    internal static bool FlattenPreparedBlocks(
        MethodDef method,
        IReadOnlyList<List<Instruction>> blockBodies,
        IReadOnlyList<BlockExit> exits,
        Random random,
        int startIndex = 0)
    {
        var body = method.Body;
        if (body == null || blockBodies.Count < 2 || blockBodies.Count != exits.Count)
            return false;

        var blockCount = blockBodies.Count;
        var bogusSlots = random.Next(2, 5);
        var switchLen = blockCount + bogusSlots;

        var allSlots = new int[switchLen];
        for (var i = 0; i < switchLen; i++)
            allSlots[i] = i;
        Shuffle(allSlots, random);

        var baseOffset = random.Next(0x1000, 0x10000000);
        var dispatchXor = random.Next(0x1000, int.MaxValue);

        var states = new int[blockCount];
        for (var b = 0; b < blockCount; b++)
            states[b] = unchecked((allSlots[b] + baseOffset) ^ dispatchXor);

        var emitOrder = ShuffledBlockOrder(blockCount, random);
        var stateVar = new Local(method.Module.CorLibTypes.Int32);
        var dispatcher = Instruction.Create(OpCodes.Nop);
        var blockHeads = new Instruction[blockCount];
        for (var b = 0; b < blockCount; b++)
            blockHeads[b] = Instruction.Create(OpCodes.Nop);

        var invalidOpExType = FrameworkReferences.Type(method.Module, "System", "InvalidOperationException");
        var invalidOpExCtor = new MemberRefUser(
            method.Module, ".ctor", MethodSig.CreateInstance(method.Module.CorLibTypes.Void), invalidOpExType);

        var defaultTrap = Instruction.Create(OpCodes.Newobj, invalidOpExCtor);
        var bogusTraps = new Instruction[bogusSlots];
        for (var k = 0; k < bogusSlots; k++)
            bogusTraps[k] = Instruction.Create(OpCodes.Newobj, invalidOpExCtor);

        var switchTargets = new Instruction[switchLen];
        for (var b = 0; b < blockCount; b++)
            switchTargets[allSlots[b]] = blockHeads[b];
        for (var k = 0; k < bogusSlots; k++)
            switchTargets[allSlots[blockCount + k]] = bogusTraps[k];

        var rebuilt = new List<Instruction>
        {
            Instruction.CreateLdcI4(states[0]),
            Instruction.Create(OpCodes.Stloc, stateVar),
            dispatcher,
            Instruction.Create(OpCodes.Ldloc, stateVar),
            Instruction.CreateLdcI4(dispatchXor),
            Instruction.Create(OpCodes.Xor),
            Instruction.CreateLdcI4(baseOffset),
            Instruction.Create(OpCodes.Sub),
            Instruction.Create(OpCodes.Switch, switchTargets),
            Instruction.Create(OpCodes.Br, defaultTrap)
        };

        foreach (var b in emitOrder)
        {
            rebuilt.Add(blockHeads[b]);
            rebuilt.AddRange(blockBodies[b]);

            var exit = exits[b];
            switch (exit.Kind)
            {
                case BlockExitKind.ReturnOrThrow:
                    if (exit.TerminalInstruction != null)
                        rebuilt.Add(exit.TerminalInstruction);
                    break;

                case BlockExitKind.Branch:
                case BlockExitKind.Fallthrough:
                    EmitXorStateTransition(rebuilt, stateVar, states[b], states[exit.TargetBlock], dispatcher);
                    break;

                case BlockExitKind.CondBranch:
                {
                    var trueHead = Instruction.Create(OpCodes.Nop);
                    rebuilt.Add(Instruction.Create(ToLongBranchOpCode(exit.CondBranchOpCode!), trueHead));
                    EmitXorStateTransition(rebuilt, stateVar, states[b], states[exit.FallthroughBlock], dispatcher);
                    rebuilt.Add(trueHead);
                    EmitXorStateTransition(rebuilt, stateVar, states[b], states[exit.TargetBlock], dispatcher);
                    break;
                }
            }
        }

        rebuilt.Add(defaultTrap);
        rebuilt.Add(Instruction.Create(OpCodes.Throw));
        foreach (var bogus in bogusTraps)
        {
            rebuilt.Add(bogus);
            rebuilt.Add(Instruction.Create(OpCodes.Throw));
        }

        body.Variables.Add(stateVar);
        body.InitLocals = true;

        var instructions = body.Instructions;
        if (startIndex > 0)
        {
            var prefix = new List<Instruction>(startIndex);
            for (var i = 0; i < startIndex; i++)
                prefix.Add(instructions[i]);

            var oldAnchor = instructions[startIndex];
            var newEntry = rebuilt[0];
            foreach (var instr in prefix)
            {
                if (ReferenceEquals(instr.Operand, oldAnchor))
                {
                    instr.Operand = newEntry;
                }
                else if (instr.Operand is IList<Instruction> targets)
                {
                    for (var k = 0; k < targets.Count; k++)
                    {
                        if (ReferenceEquals(targets[k], oldAnchor))
                            targets[k] = newEntry;
                    }
                }
            }

            foreach (var eh in body.ExceptionHandlers)
            {
                if (ReferenceEquals(eh.TryStart, oldAnchor))
                    eh.TryStart = newEntry;
                if (ReferenceEquals(eh.TryEnd, oldAnchor))
                    eh.TryEnd = newEntry;
                if (ReferenceEquals(eh.FilterStart, oldAnchor))
                    eh.FilterStart = newEntry;
                if (ReferenceEquals(eh.HandlerStart, oldAnchor))
                    eh.HandlerStart = newEntry;
                if (ReferenceEquals(eh.HandlerEnd, oldAnchor))
                    eh.HandlerEnd = newEntry;
            }

            instructions.Clear();
            foreach (var instr in prefix)
                instructions.Add(instr);
            foreach (var instr in rebuilt)
                instructions.Add(instr);
        }
        else
        {
            instructions.Clear();
            foreach (var instr in rebuilt)
                instructions.Add(instr);
        }

        if (body.MaxStack == 0)
        {
            body.KeepOldMaxStack = false;
        }
        else if (body.KeepOldMaxStack)
        {
            body.MaxStack = (ushort)Math.Max((int)body.MaxStack, 8);
        }
        body.UpdateInstructionOffsets();
        return true;
    }

    private static void EmitXorStateTransition(
        List<Instruction> rebuilt,
        Local stateVar,
        int currentState,
        int nextState,
        Instruction dispatcher)
    {
        rebuilt.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
        rebuilt.Add(Instruction.CreateLdcI4(currentState ^ nextState));
        rebuilt.Add(Instruction.Create(OpCodes.Xor));
        rebuilt.Add(Instruction.Create(OpCodes.Stloc, stateVar));
        rebuilt.Add(Instruction.Create(OpCodes.Br, dispatcher));
    }

    private static int[] ShuffledBlockOrder(int blockCount, Random random)
    {
        var order = new int[blockCount];
        for (var i = 0; i < blockCount; i++)
            order[i] = i;

        Shuffle(order, random);

        // Ensure physical emission order is genuinely permuted whenever >= 2 blocks exist.
        if (blockCount >= 2 && IsIdentityOrder(order))
        {
            var swapIndex = random.Next(1, blockCount);
            (order[0], order[swapIndex]) = (order[swapIndex], order[0]);
        }

        return order;
    }

    private static bool IsIdentityOrder(int[] order)
    {
        for (var i = 0; i < order.Length; i++)
        {
            if (order[i] != i)
                return false;
        }
        return true;
    }

    private static void Shuffle(int[] values, Random random)
    {
        for (var i = values.Length - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }

    private static OpCode ToLongBranchOpCode(OpCode opCode) => opCode.Code switch
    {
        Code.Brfalse_S => OpCodes.Brfalse,
        Code.Brtrue_S => OpCodes.Brtrue,
        Code.Beq_S => OpCodes.Beq,
        Code.Bge_S => OpCodes.Bge,
        Code.Bgt_S => OpCodes.Bgt,
        Code.Ble_S => OpCodes.Ble,
        Code.Blt_S => OpCodes.Blt,
        Code.Bne_Un_S => OpCodes.Bne_Un,
        Code.Bge_Un_S => OpCodes.Bge_Un,
        Code.Bgt_Un_S => OpCodes.Bgt_Un,
        Code.Ble_Un_S => OpCodes.Ble_Un,
        Code.Blt_Un_S => OpCodes.Blt_Un,
        _ => opCode
    };

    internal static SortedSet<int> CollectLeaders(IList<Instruction> instructions, int startIndex = 0)
    {
        var leaders = new SortedSet<int> { startIndex };
        for (var i = startIndex; i < instructions.Count; i++)
        {
            var instr = instructions[i];
            var flow = instr.OpCode.FlowControl;
            if (flow is FlowControl.Branch or FlowControl.Cond_Branch)
            {
                switch (instr.Operand)
                {
                    case Instruction target:
                    {
                        var targetIndex = instructions.IndexOf(target);
                        if (targetIndex >= startIndex)
                            leaders.Add(targetIndex);
                        break;
                    }
                    case IList<Instruction> targets:
                        foreach (var target in targets)
                        {
                            if (target == null)
                                continue;
                            var targetIndex = instructions.IndexOf(target);
                            if (targetIndex >= startIndex)
                                leaders.Add(targetIndex);
                        }
                        break;
                }

                if (i + 1 < instructions.Count)
                    leaders.Add(i + 1);
            }
            else if (flow is FlowControl.Return or FlowControl.Throw || instr.OpCode.Code == Code.Jmp)
            {
                if (i + 1 < instructions.Count)
                    leaders.Add(i + 1);
            }
        }

        return leaders;
    }

    internal const int UnreachableDepth = -1;

    internal static int[]? ComputeDepthBefore(MethodDef method)
    {
        var body = method.Body;
        if (body == null)
            return null;

        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return Array.Empty<int>();

        var indexOf = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
            indexOf[instructions[i]] = i;

        var depthBefore = new int[instructions.Count];
        Array.Fill(depthBefore, UnreachableDepth);

        var queue = new Queue<int>();

        bool Enqueue(int index, int depth)
        {
            if (index < 0 || index >= instructions.Count)
                return false;

            if (depthBefore[index] == UnreachableDepth)
            {
                depthBefore[index] = depth;
                queue.Enqueue(index);
                return true;
            }

            return depthBefore[index] == depth;
        }

        if (!Enqueue(0, 0))
            return null;

        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                if (eh.TryStart != null && eh.TryStart != eh.TryEnd &&
                    indexOf.TryGetValue(eh.TryStart, out var tryIdx) && !Enqueue(tryIdx, 0))
                    return null;

                if (eh.FilterStart != null &&
                    indexOf.TryGetValue(eh.FilterStart, out var filterIdx) && !Enqueue(filterIdx, 1))
                    return null;

                if (eh.HandlerStart != null && eh.HandlerStart != eh.HandlerEnd &&
                    indexOf.TryGetValue(eh.HandlerStart, out var handlerIdx))
                {
                    var handlerDepth = eh.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter
                        ? 1
                        : 0;
                    if (!Enqueue(handlerIdx, handlerDepth))
                        return null;
                }
            }
        }

        var hasReturnValue = method.ReturnType?.RemovePinnedAndModifiers()?.ElementType is { } retType &&
                             retType != ElementType.Void;

        while (queue.Count > 0)
        {
            var idx = queue.Dequeue();
            var instr = instructions[idx];
            var depth = depthBefore[idx];

            instr.CalculateStackUsage(hasReturnValue, out var pushes, out var pops);
            int nextDepth;
            if (pops < 0)
            {
                // StackBehaviour.PopAll (leave, leave.s, endfinally) clears the evaluation stack.
                nextDepth = pushes;
            }
            else
            {
                nextDepth = depth - pops + pushes;
                if (nextDepth < 0)
                    return null;
            }

            switch (instr.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                    if (instr.Operand is not Instruction branchTarget ||
                        !indexOf.TryGetValue(branchTarget, out var branchIdx) ||
                        !Enqueue(branchIdx, nextDepth))
                        return null;
                    break;

                case FlowControl.Cond_Branch:
                    if (idx + 1 < instructions.Count && !Enqueue(idx + 1, nextDepth))
                        return null;

                    switch (instr.Operand)
                    {
                        case Instruction condTarget:
                            if (!indexOf.TryGetValue(condTarget, out var condIdx) || !Enqueue(condIdx, nextDepth))
                                return null;
                            break;
                        case IList<Instruction> switchTargets:
                            foreach (var target in switchTargets)
                            {
                                if (target == null ||
                                    !indexOf.TryGetValue(target, out var switchIdx) ||
                                    !Enqueue(switchIdx, nextDepth))
                                    return null;
                            }
                            break;
                    }
                    break;

                case FlowControl.Return:
                case FlowControl.Throw:
                    break;

                case FlowControl.Call:
                    if (instr.OpCode.Code != Code.Jmp && idx + 1 < instructions.Count && !Enqueue(idx + 1, nextDepth))
                        return null;
                    break;

                default:
                    if (idx + 1 < instructions.Count && !Enqueue(idx + 1, nextDepth))
                        return null;
                    break;
            }
        }

        return depthBefore;
    }

    internal static bool HasTailPrefixBefore(IList<Instruction> instructions, int index)
    {
        for (var j = index - 1; j >= 0 && ObfuscatorHelpers.IsPrefix(instructions[j]); j--)
        {
            if (instructions[j].OpCode.Code == Code.Tailcall)
                return true;
        }

        return false;
    }

    internal static bool IsTailCallReturnBoundary(IList<Instruction> instructions, int index) =>
        index >= 2 &&
        index < instructions.Count &&
        instructions[index].OpCode.Code == Code.Ret &&
        instructions[index - 1].OpCode.Code is Code.Call or Code.Calli or Code.Callvirt &&
        HasTailPrefixBefore(instructions, index - 1);
}
