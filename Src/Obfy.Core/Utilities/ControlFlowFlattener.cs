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

        var leaders = CollectLeaders(instructions, startIndex, instructions.Count);
        var leaderList = leaders.ToList();
        if (leaderList.Count < 2)
            return false;

        if (!TryBuildCfgBlocks(
                instructions,
                depthBefore,
                leaderList,
                instructions.Count,
                allowExternalLeave: false,
                out var blockBodies,
                out var exits))
        {
            return false;
        }

        return FlattenPreparedBlocks(method, blockBodies, exits, random, startIndex);
    }

    /// <summary>
    /// Flattens disjoint leaf <c>try</c>, <c>catch</c>, and <c>finally</c> interiors in-place
    /// without altering enclosing exception handler boundaries or external branches.
    /// </summary>
    internal static bool TryFlattenEhRegions(MethodDef method, Random random)
    {
        var body = method.Body;
        if (body == null || !body.HasExceptionHandlers || body.Instructions.Count == 0)
            return false;

        var instructions = body.Instructions;
        var indexOf = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
            indexOf[instructions[i]] = i;

        var depthBefore = ComputeDepthBefore(method);
        if (depthBefore == null)
            return false;

        var allEhSpans = new List<(int Start, int End)>();
        var ehBoundaryIndices = new HashSet<int>();
        var rawCandidates = new List<(int Start, int End, bool IsCatch, ITypeDefOrRef? CatchType)>();
        var seenTries = new HashSet<(int Start, int End)>();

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

            if (tryStart < tryEnd)
                allEhSpans.Add((tryStart, tryEnd));
            if (handlerStart < handlerEnd)
                allEhSpans.Add((handlerStart, handlerEnd));

            ehBoundaryIndices.Add(tryStart);
            ehBoundaryIndices.Add(tryEnd);
            ehBoundaryIndices.Add(handlerStart);
            ehBoundaryIndices.Add(handlerEnd);

            if (eh.FilterStart != null)
            {
                if (!indexOf.TryGetValue(eh.FilterStart, out var filterStart))
                    return false;
                ehBoundaryIndices.Add(filterStart);
                if (filterStart < handlerStart)
                    allEhSpans.Add((filterStart, handlerStart));
            }

            if (tryStart < tryEnd && seenTries.Add((tryStart, tryEnd)))
                rawCandidates.Add((tryStart, tryEnd, IsCatch: false, CatchType: null));

            if (eh.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Finally &&
                handlerStart < handlerEnd)
            {
                var isCatch = eh.HandlerType == ExceptionHandlerType.Catch;
                rawCandidates.Add((handlerStart, handlerEnd, isCatch, isCatch ? eh.CatchType : null));
            }
        }

        if (rawCandidates.Count == 0)
            return false;

        var targetsOf = new int[instructions.Count][];
        for (var i = 0; i < instructions.Count; i++)
        {
            var instr = instructions[i];
            if (instr.Operand is Instruction target)
            {
                if (!indexOf.TryGetValue(target, out var tidx))
                    return false;
                targetsOf[i] = [tidx];
            }
            else if (instr.Operand is IList<Instruction> switchTargets)
            {
                var list = new int[switchTargets.Count];
                for (var t = 0; t < switchTargets.Count; t++)
                {
                    if (switchTargets[t] == null || !indexOf.TryGetValue(switchTargets[t], out var tidx))
                        return false;
                    list[t] = tidx;
                }

                targetsOf[i] = list;
            }
            else
            {
                targetsOf[i] = Array.Empty<int>();
            }
        }

        var preparedRegions = new List<(int Start, int End, List<List<Instruction>> BlockBodies, List<BlockExit> Exits, TypeSig? CatchSpillType)>();
        foreach (var (rawStart, rawEnd, isCatch, catchType) in rawCandidates)
        {
            if (!TryPrepareEhRegion(
                    method,
                    instructions,
                    depthBefore,
                    allEhSpans,
                    ehBoundaryIndices,
                    targetsOf,
                    rawStart,
                    rawEnd,
                    isCatch,
                    catchType,
                    out var regionStart,
                    out var catchSpillType,
                    out var blockBodies,
                    out var exits))
            {
                continue;
            }

            preparedRegions.Add((regionStart, rawEnd, blockBodies, exits, catchSpillType));
        }

        if (preparedRegions.Count == 0)
            return false;

        preparedRegions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var disjointRegions = new List<(int Start, int End, List<List<Instruction>> BlockBodies, List<BlockExit> Exits, TypeSig? CatchSpillType)>(preparedRegions.Count);
        var lastEnd = 0;
        foreach (var region in preparedRegions)
        {
            if (region.Start < lastEnd)
                continue;
            disjointRegions.Add(region);
            lastEnd = region.End;
        }

        if (disjointRegions.Count == 0)
            return false;

        // Widen all short branches/leaves before expanding sub-ranges so earlier/outer branches do not overflow.
        body.SimplifyBranches();

        var flattenedAny = false;
        for (var i = disjointRegions.Count - 1; i >= 0; i--)
        {
            var r = disjointRegions[i];
            if (FlattenPreparedBlocks(method, r.BlockBodies, r.Exits, random, r.Start, r.End, r.CatchSpillType))
                flattenedAny = true;
        }

        if (flattenedAny)
        {
            body.OptimizeBranches();
            body.UpdateInstructionOffsets();
        }

        return flattenedAny;
    }

    private static bool TryPrepareEhRegion(
        MethodDef method,
        IList<Instruction> instructions,
        int[] depthBefore,
        List<(int Start, int End)> allEhSpans,
        HashSet<int> ehBoundaryIndices,
        int[][] targetsOf,
        int rawStart,
        int rawEnd,
        bool isCatch,
        ITypeDefOrRef? catchType,
        out int regionStart,
        out TypeSig? catchSpillType,
        out List<List<Instruction>> blockBodies,
        out List<BlockExit> exits)
    {
        regionStart = rawStart;
        catchSpillType = null;
        blockBodies = new List<List<Instruction>>();
        exits = new List<BlockExit>();

        if (isCatch)
        {
            var k = rawStart;
            var hitFlowBeforeZero = false;
            while (k < rawEnd && depthBefore[k] != 0)
            {
                var flow = instructions[k].OpCode.FlowControl;
                if (flow is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw ||
                    instructions[k].OpCode.Code is Code.Jmp or Code.Switch)
                {
                    hitFlowBeforeZero = true;
                    break;
                }

                k++;
            }

            if (hitFlowBeforeZero)
            {
                // Release-compiled catch handlers often consume the exception directly on the eval stack
                // across a conditional branch (e.g. `if (ex.Message.Length > 3)`) without a `stloc`.
                // Spill the CLR-pushed exception into a synthetic local at HandlerStart so block 0 can
                // enter the switch dispatcher with an empty stack.
                if (catchType == null || depthBefore[rawStart] != 1)
                    return false;

                catchSpillType = catchType.ToTypeSig();
                if (catchSpillType == null)
                    return false;

                regionStart = rawStart;
            }
            else
            {
                if (k >= rawEnd || depthBefore[k] != 0 || (k > rawStart && ObfuscatorHelpers.IsPrefix(instructions[k - 1])))
                    return false;

                regionStart = k;
            }
        }

        if (rawEnd - regionStart < 4 || (catchSpillType == null && depthBefore[regionStart] != 0))
            return false;

        // Skip regions containing nested or partially overlapping EH spans; outer enclosing spans remain safe.
        foreach (var (oStart, oEnd) in allEhSpans)
        {
            if (Math.Max(regionStart, oStart) < Math.Min(rawEnd, oEnd) &&
                !(oStart == regionStart && oEnd == rawEnd) &&
                !(oStart <= regionStart && rawEnd <= oEnd))
            {
                return false;
            }
        }

        foreach (var boundary in ehBoundaryIndices)
        {
            if (regionStart < boundary && boundary < rawEnd)
                return false;
        }

        if (ObfuscatorHelpers.IsPrefix(instructions[rawEnd - 1]))
            return false;

        // A leaf EH region cannot fall through past TryEnd / HandlerEnd.
        if (instructions[rawEnd - 1].OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw))
            return false;

        for (var i = 0; i < instructions.Count; i++)
        {
            if (i >= regionStart && i < rawEnd)
                continue;

            foreach (var tidx in targetsOf[i])
            {
                if ((catchSpillType != null ? regionStart <= tidx : regionStart < tidx) && tidx < rawEnd)
                    return false;
            }
        }

        for (var i = regionStart; i < rawEnd; i++)
        {
            var instr = instructions[i];
            if (instr.OpCode.Code is Code.Jmp or Code.Switch or Code.Ret or Code.Endfilter or Code.Localloc)
                return false;

            if (instr.OpCode.Code is Code.Leave or Code.Leave_S)
            {
                if (targetsOf[i].Length != 1)
                    return false;
                var targetIdx = targetsOf[i][0];
                if (targetIdx >= rawStart && targetIdx < rawEnd)
                    return false;
            }
            else
            {
                foreach (var tidx in targetsOf[i])
                {
                    if (tidx < regionStart || tidx >= rawEnd || (catchSpillType != null && tidx == regionStart))
                        return false;
                }
            }
        }

        var leaders = CollectLeaders(instructions, regionStart, rawEnd);
        var leaderList = leaders.ToList();
        if (leaderList.Count >= 2)
        {
            return TryBuildCfgBlocks(
                instructions,
                depthBefore,
                leaderList,
                rawEnd,
                allowExternalLeave: true,
                out blockBodies,
                out exits,
                allowEntryDepthOne: catchSpillType != null);
        }

        if (catchSpillType != null || rawEnd - regionStart < 6)
            return false;

        var terminal = instructions[rawEnd - 1];
        if (terminal.OpCode.Code is not (Code.Leave or Code.Leave_S or Code.Throw or Code.Rethrow or Code.Endfinally))
            return false;

        return TryBuildLinearBlocks(
            method,
            instructions,
            regionStart,
            rawEnd - 1,
            terminal,
            chunkSize: 3,
            out blockBodies,
            out exits);
    }

    private static bool TryBuildCfgBlocks(
        IList<Instruction> instructions,
        int[] depthBefore,
        List<int> leaderList,
        int regionEnd,
        bool allowExternalLeave,
        out List<List<Instruction>> blockBodies,
        out List<BlockExit> exits,
        bool allowEntryDepthOne = false)
    {
        blockBodies = new List<List<Instruction>>();
        exits = new List<BlockExit>();

        var blocks = new List<(int Start, int End)>(leaderList.Count);
        for (var i = 0; i < leaderList.Count; i++)
        {
            var start = leaderList[i];
            var end = i + 1 < leaderList.Count ? leaderList[i + 1] : regionEnd;
            if (end <= start)
                return false;
            blocks.Add((start, end));
        }

        for (var idx = 0; idx < blocks.Count; idx++)
        {
            var (start, end) = blocks[idx];
            var expectedDepth = idx == 0 && allowEntryDepthOne ? 1 : 0;
            if (depthBefore[start] != expectedDepth)
                return false;
            if (ObfuscatorHelpers.IsPrefix(instructions[end - 1]))
                return false;
            if (end < regionEnd &&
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

        for (var b = 0; b < blocks.Count; b++)
        {
            var (start, end) = blocks[b];
            var last = instructions[end - 1];
            var flow = last.OpCode.FlowControl;
            var isExternalLeave = allowExternalLeave && last.OpCode.Code is Code.Leave or Code.Leave_S;
            var copyEnd = !isExternalLeave && flow is FlowControl.Branch or FlowControl.Cond_Branch
                ? end - 1
                : end;

            var blockBody = new List<Instruction>(copyEnd - start);
            for (var i = start; i < copyEnd; i++)
                blockBody.Add(instructions[i]);
            blockBodies.Add(blockBody);

            if (isExternalLeave || flow is FlowControl.Return or FlowControl.Throw)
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
            else if (!allowExternalLeave && last.OpCode != OpCodes.Ret)
            {
                exits.Add(new BlockExit(
                    BlockExitKind.ReturnOrThrow,
                    TerminalInstruction: Instruction.Create(OpCodes.Ret)));
            }
            else if (!allowExternalLeave)
            {
                exits.Add(new BlockExit(BlockExitKind.ReturnOrThrow));
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryBuildLinearBlocks(
        MethodDef method,
        IList<Instruction> instructions,
        int startIndex,
        int endIndexExclTerminal,
        Instruction terminalInstruction,
        int chunkSize,
        out List<List<Instruction>> blockBodies,
        out List<BlockExit> exits)
    {
        blockBodies = new List<List<Instruction>>();
        exits = new List<BlockExit>();

        var workCount = endIndexExclTerminal - startIndex;
        if (workCount < chunkSize)
            return false;

        // The dispatcher is re-entered via `br dispatcher` between chunks, so every chunk boundary
        // that precedes such a branch MUST sit on an empty evaluation stack; otherwise the dispatcher
        // is reachable at differing stack depths and the JIT rejects the body as unverifiable.
        var hasReturnValue = method.ReturnType?.RemovePinnedAndModifiers()?.ElementType is { } retType &&
                             retType != ElementType.Void;
        var depthAfter = new int[workCount];
        var depth = 0;
        for (var i = 0; i < workCount; i++)
        {
            instructions[startIndex + i].CalculateStackUsage(hasReturnValue, out var pushes, out var pops);
            depth = pops < 0 ? pushes : depth - pops + pushes;
            if (depth < 0)
                return false;
            depthAfter[i] = depth;
        }

        var current = new List<Instruction>();
        for (var i = 0; i < workCount; i++)
        {
            var instr = instructions[startIndex + i];
            current.Add(instr);
            if (depthAfter[i] == 0 &&
                current.Count >= chunkSize &&
                i + 1 < workCount &&
                instr.OpCode.FlowControl != FlowControl.Meta &&
                !HasTailPrefixBefore(instructions, startIndex + i))
            {
                blockBodies.Add(current);
                current = new List<Instruction>();
            }
        }
        if (current.Count > 0)
            blockBodies.Add(current);

        if (blockBodies.Count < 2)
            return false;

        blockBodies[^1].Add(terminalInstruction);
        for (var c = 0; c < blockBodies.Count; c++)
        {
            exits.Add(c + 1 < blockBodies.Count
                ? new BlockExit(BlockExitKind.Fallthrough, TargetBlock: c + 1)
                : new BlockExit(BlockExitKind.ReturnOrThrow));
        }

        return true;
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
        int startIndex = 0,
        int endIndex = -1,
        TypeSig? catchSpillType = null)
    {
        var body = method.Body;
        if (body == null || blockBodies.Count < 2 || blockBodies.Count != exits.Count)
            return false;

        var instructions = body.Instructions;
        var isSubRange = endIndex >= 0;
        if (isSubRange && (startIndex < 0 || endIndex > instructions.Count || endIndex <= startIndex))
            return false;

        Local? catchLocal = null;
        if (catchSpillType != null)
        {
            if (!isSubRange)
                return false;
            catchLocal = new Local(catchSpillType);
        }

        var blockCount = blockBodies.Count;
        var bogusSlots = random.Next(2, 5);
        var switchLen = blockCount + bogusSlots;

        var allSlots = new int[switchLen];
        for (var i = 0; i < switchLen; i++)
            allSlots[i] = i;
        Shuffle(allSlots, random);

        // AUD-015: Diversify state encoding per flattened method/region across XorOffset, Affine, and 2-round Feistel.
        var encodingKind = (StateEncodingKind)random.Next(3);
        var stateEncoding = CreateStateEncoding(encodingKind, random);
        var useAddTransitions = random.Next(2) == 0;

        var states = new int[blockCount];
        for (var b = 0; b < blockCount; b++)
            states[b] = EncodeState(allSlots[b], stateEncoding);

        var bogusStates = new int[bogusSlots];
        for (var k = 0; k < bogusSlots; k++)
            bogusStates[k] = EncodeState(allSlots[blockCount + k], stateEncoding);

        var emitOrder = ShuffledBlockOrder(blockCount, random);
        Local? feistelL = null;
        Local? feistelR = null;
        if (stateEncoding.Kind == StateEncodingKind.Feistel2)
        {
            feistelL = new Local(method.Module.CorLibTypes.Int32);
            feistelR = new Local(method.Module.CorLibTypes.Int32);
        }
        var stateVar = new Local(method.Module.CorLibTypes.Int32);
        var dispatcher = Instruction.Create(OpCodes.Nop);
        var blockHeads = new Instruction[blockCount];
        for (var b = 0; b < blockCount; b++)
            blockHeads[b] = Instruction.Create(OpCodes.Nop);

        var trapCtors = BuildDiversifiedTrapCtors(method.Module);
        var defaultTrap = Instruction.Create(OpCodes.Newobj, trapCtors[random.Next(trapCtors.Length)]);

        // AUD-015: Build realistic bogus blocks (decoy state-machine loops and arithmetic + diversified throws).
        var bogusBlocks = new List<Instruction>[bogusSlots];
        var bogusHeads = new Instruction[bogusSlots];
        for (var k = 0; k < bogusSlots; k++)
        {
            var block = BuildRealisticBogusBlock(
                stateVar,
                dispatcher,
                bogusStates[k],
                states[random.Next(blockCount)],
                bogusStates[(k + 1) % bogusSlots],
                trapCtors,
                loopBack: (k & 1) == 0,
                random);
            bogusBlocks[k] = block;
            bogusHeads[k] = block[0];
        }

        var switchTargets = new Instruction[switchLen];
        for (var b = 0; b < blockCount; b++)
            switchTargets[allSlots[b]] = blockHeads[b];
        for (var k = 0; k < bogusSlots; k++)
            switchTargets[allSlots[blockCount + k]] = bogusHeads[k];

        var rebuilt = new List<Instruction>();
        if (catchLocal != null)
            rebuilt.Add(Instruction.Create(OpCodes.Stloc, catchLocal));
        rebuilt.Add(Instruction.CreateLdcI4(states[0]));
        rebuilt.Add(Instruction.Create(OpCodes.Stloc, stateVar));
        rebuilt.Add(dispatcher);
        EmitDecodeStateToSlot(rebuilt, stateVar, stateEncoding, feistelL, feistelR);
        rebuilt.Add(Instruction.Create(OpCodes.Switch, switchTargets));
        rebuilt.Add(Instruction.Create(OpCodes.Br, defaultTrap));

        // Interleave realistic bogus blocks among real blocks in emission order.
        var bogusEmitIndex = 0;
        foreach (var b in emitOrder)
        {
            if (bogusEmitIndex < bogusSlots && random.Next(2) == 0)
            {
                rebuilt.AddRange(bogusBlocks[bogusEmitIndex++]);
            }

            rebuilt.Add(blockHeads[b]);
            if (b == 0 && catchLocal != null)
                rebuilt.Add(Instruction.Create(OpCodes.Ldloc, catchLocal));
            var blockBody = blockBodies[b];
            for (var i = 0; i < blockBody.Count; i++)
            {
                var instr = blockBody[i];
                if (isSubRange && b == 0 && i == 0 && ReferenceEquals(instr, instructions[startIndex]))
                {
                    // Mutating instructions[startIndex] in-place below preserves external EH/branch pointers;
                    // clone blockBodies[0][0] so the original instruction stays intact inside block 0.
                    instr = new Instruction(instr.OpCode, instr.Operand)
                    {
                        SequencePoint = instr.SequencePoint
                    };
                }
                else if (instr.OpCode == OpCodes.Leave_S)
                {
                    instr.OpCode = OpCodes.Leave;
                }

                rebuilt.Add(instr);
            }

            var exit = exits[b];
            switch (exit.Kind)
            {
                case BlockExitKind.ReturnOrThrow:
                    if (exit.TerminalInstruction != null)
                        rebuilt.Add(exit.TerminalInstruction);
                    break;

                case BlockExitKind.Branch:
                case BlockExitKind.Fallthrough:
                    EmitStateTransition(rebuilt, stateVar, states[b], states[exit.TargetBlock], dispatcher, useAddTransitions);
                    break;

                case BlockExitKind.CondBranch:
                {
                    if (TryEmitBranchlessStateTransition(
                            rebuilt,
                            stateVar,
                            exit.CondBranchOpCode!,
                            states[b],
                            states[exit.TargetBlock],
                            states[exit.FallthroughBlock],
                            dispatcher))
                    {
                        break;
                    }

                    var trueHead = Instruction.Create(OpCodes.Nop);
                    rebuilt.Add(Instruction.Create(ToLongBranchOpCode(exit.CondBranchOpCode!), trueHead));
                    EmitStateTransition(rebuilt, stateVar, states[b], states[exit.FallthroughBlock], dispatcher, useAddTransitions);
                    rebuilt.Add(trueHead);
                    EmitStateTransition(rebuilt, stateVar, states[b], states[exit.TargetBlock], dispatcher, useAddTransitions);
                    break;
                }
            }
        }

        while (bogusEmitIndex < bogusSlots)
            rebuilt.AddRange(bogusBlocks[bogusEmitIndex++]);

        rebuilt.Add(defaultTrap);
        rebuilt.Add(Instruction.Create(OpCodes.Throw));

        if (catchLocal != null)
            body.Variables.Add(catchLocal);
        if (feistelL != null)
        {
            body.Variables.Add(feistelL);
            body.Variables.Add(feistelR!);
        }
        // Keep stateVar as the last variable added so callers/tests inspecting Variables.Last() locate it.
        body.Variables.Add(stateVar);
        body.InitLocals = true;

        if (isSubRange)
        {
            var anchor = instructions[startIndex];
            if (catchLocal != null)
            {
                anchor.OpCode = OpCodes.Stloc;
                anchor.Operand = catchLocal;
            }
            else
            {
                ObfuscatorHelpers.SetLdcI4(anchor, states[0]);
            }
            anchor.SequencePoint = null;

            for (var i = endIndex - 1; i > startIndex; i--)
                instructions.RemoveAt(i);
            for (var i = 1; i < rebuilt.Count; i++)
                instructions.Insert(startIndex + i, rebuilt[i]);
        }
        else if (startIndex > 0)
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

    private static bool TryEmitBranchlessStateTransition(
        List<Instruction> rebuilt,
        Local stateVar,
        OpCode condBranchOpCode,
        int currentState,
        int takenState,
        int fallthroughState,
        Instruction dispatcher)
    {
        switch (condBranchOpCode.Code)
        {
            case Code.Beq:
            case Code.Beq_S:
                rebuilt.Add(Instruction.Create(OpCodes.Ceq));
                break;

            case Code.Bne_Un:
            case Code.Bne_Un_S:
                rebuilt.Add(Instruction.Create(OpCodes.Ceq));
                rebuilt.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                rebuilt.Add(Instruction.Create(OpCodes.Ceq));
                break;

            case Code.Blt:
            case Code.Blt_S:
                rebuilt.Add(Instruction.Create(OpCodes.Clt));
                break;

            case Code.Blt_Un:
            case Code.Blt_Un_S:
                rebuilt.Add(Instruction.Create(OpCodes.Clt_Un));
                break;

            case Code.Bgt:
            case Code.Bgt_S:
                rebuilt.Add(Instruction.Create(OpCodes.Cgt));
                break;

            case Code.Bgt_Un:
            case Code.Bgt_Un_S:
                rebuilt.Add(Instruction.Create(OpCodes.Cgt_Un));
                break;

            default:
                return false;
        }

        var takenDelta = currentState ^ takenState;
        var fallDelta = currentState ^ fallthroughState;
        var diffDelta = takenDelta ^ fallDelta;

        rebuilt.Add(Instruction.Create(OpCodes.Neg));
        rebuilt.Add(Instruction.CreateLdcI4(diffDelta));
        rebuilt.Add(Instruction.Create(OpCodes.And));
        rebuilt.Add(Instruction.CreateLdcI4(fallDelta));
        rebuilt.Add(Instruction.Create(OpCodes.Xor));
        rebuilt.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
        rebuilt.Add(Instruction.Create(OpCodes.Xor));
        rebuilt.Add(Instruction.Create(OpCodes.Stloc, stateVar));
        rebuilt.Add(Instruction.Create(OpCodes.Br, dispatcher));
        return true;
    }

    private static void EmitStateTransition(
        List<Instruction> rebuilt,
        Local stateVar,
        int currentState,
        int nextState,
        Instruction dispatcher,
        bool useAdd)
    {
        rebuilt.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
        if (useAdd)
        {
            rebuilt.Add(Instruction.CreateLdcI4(unchecked(nextState - currentState)));
            rebuilt.Add(Instruction.Create(OpCodes.Add));
        }
        else
        {
            rebuilt.Add(Instruction.CreateLdcI4(currentState ^ nextState));
            rebuilt.Add(Instruction.Create(OpCodes.Xor));
        }
        rebuilt.Add(Instruction.Create(OpCodes.Stloc, stateVar));
        rebuilt.Add(Instruction.Create(OpCodes.Br, dispatcher));
    }

    internal enum StateEncodingKind : byte
    {
        XorOffset = 0,
        Affine = 1,
        Feistel2 = 2
    }

    private readonly record struct StateEncoding(
        StateEncodingKind Kind,
        int ParamA,
        int ParamB,
        int ParamC,
        int ParamD);

    private static StateEncoding CreateStateEncoding(StateEncodingKind kind, Random random)
    {
        switch (kind)
        {
            case StateEncodingKind.XorOffset:
            {
                var baseOffset = random.Next(0x1000, 0x10000000);
                var dispatchXor = random.Next(0x1000, int.MaxValue);
                return new StateEncoding(kind, baseOffset, dispatchXor, 0, 0);
            }

            case StateEncodingKind.Affine:
            {
                var mult = (random.Next(0x1000, 0x3FFFFFFF) << 1) | 1; // guaranteed odd -> invertible mod 2^32
                var inv = ModInverse32(mult);
                var add = random.Next(0x1000, int.MaxValue);
                return new StateEncoding(kind, mult, inv, add, 0);
            }

            case StateEncodingKind.Feistel2:
            {
                var salt = random.Next(0x10000, 0x3FFFFFFF);
                var k1 = random.Next(1, 0xFFFF);
                var k2 = random.Next(1, 0xFFFF);
                var fMult = (random.Next(0x100, 0x3FFF) << 1) | 1;
                return new StateEncoding(kind, salt, k1, k2, fMult);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static int ModInverse32(int oddValue)
    {
        unchecked
        {
            var a = (uint)oddValue;
            var x = a; // Newton-Raphson mod 2^32 (converges in 5 iterations)
            for (var i = 0; i < 5; i++)
                x *= 2u - a * x;
            return (int)x;
        }
    }

    private static uint FeistelRoundF(uint x, uint key, uint mult) =>
        unchecked((((x * mult) ^ key) + (x >> 5)) & 0xFFFFu);

    private static int EncodeState(int slot, in StateEncoding enc)
    {
        unchecked
        {
            switch (enc.Kind)
            {
                case StateEncodingKind.XorOffset:
                    return (slot + enc.ParamA) ^ enc.ParamB;

                case StateEncodingKind.Affine:
                    return slot * enc.ParamA + enc.ParamC;

                case StateEncodingKind.Feistel2:
                {
                    var u = (uint)(slot + enc.ParamA);
                    var l0 = u >> 16;
                    var r0 = u & 0xFFFFu;
                    var l1 = r0;
                    var r1 = l0 ^ FeistelRoundF(r0, (uint)enc.ParamB, (uint)enc.ParamD);
                    var l2 = r1;
                    var r2 = l1 ^ FeistelRoundF(r1, (uint)enc.ParamC, (uint)enc.ParamD);
                    return (int)((l2 << 16) | r2);
                }

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
    }

    private static void EmitDecodeStateToSlot(
        List<Instruction> rebuilt,
        Local stateVar,
        in StateEncoding enc,
        Local? feistelL,
        Local? feistelR)
    {
        switch (enc.Kind)
        {
            case StateEncodingKind.XorOffset:
                rebuilt.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
                rebuilt.Add(Instruction.CreateLdcI4(enc.ParamB));
                rebuilt.Add(Instruction.Create(OpCodes.Xor));
                rebuilt.Add(Instruction.CreateLdcI4(enc.ParamA));
                rebuilt.Add(Instruction.Create(OpCodes.Sub));
                break;

            case StateEncodingKind.Affine:
                // slot = (state - add) * inv
                rebuilt.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
                rebuilt.Add(Instruction.CreateLdcI4(enc.ParamC));
                rebuilt.Add(Instruction.Create(OpCodes.Sub));
                rebuilt.Add(Instruction.CreateLdcI4(enc.ParamB));
                rebuilt.Add(Instruction.Create(OpCodes.Mul));
                break;

            case StateEncodingKind.Feistel2:
                // Inverse 2-round 16-bit Feistel network:
                // r1 = l2 = (uint)state >> 16
                // l1 = r2 ^ F(r1, k2) = (state & 0xFFFF) ^ F(r1, k2)
                // r0 = l1
                // l0 = r1 ^ F(r0, k1)
                // slot = ((l0 << 16) | r0) - salt
                rebuilt.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
                rebuilt.Add(Instruction.CreateLdcI4(16));
                rebuilt.Add(Instruction.Create(OpCodes.Shr_Un));
                rebuilt.Add(Instruction.Create(OpCodes.Stloc, feistelR!)); // feistelR = r1

                rebuilt.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
                rebuilt.Add(Instruction.CreateLdcI4(0xFFFF));
                rebuilt.Add(Instruction.Create(OpCodes.And));
                EmitFeistelF(rebuilt, feistelR!, enc.ParamC, enc.ParamD);
                rebuilt.Add(Instruction.Create(OpCodes.Xor));
                rebuilt.Add(Instruction.Create(OpCodes.Stloc, feistelL!)); // feistelL = l1 = r0

                rebuilt.Add(Instruction.Create(OpCodes.Ldloc, feistelR!));
                EmitFeistelF(rebuilt, feistelL!, enc.ParamB, enc.ParamD);
                rebuilt.Add(Instruction.Create(OpCodes.Xor)); // stack: l0
                rebuilt.Add(Instruction.CreateLdcI4(16));
                rebuilt.Add(Instruction.Create(OpCodes.Shl));
                rebuilt.Add(Instruction.Create(OpCodes.Ldloc, feistelL!));
                rebuilt.Add(Instruction.Create(OpCodes.Or));
                rebuilt.Add(Instruction.CreateLdcI4(enc.ParamA));
                rebuilt.Add(Instruction.Create(OpCodes.Sub));
                break;
        }
    }

    private static void EmitFeistelF(List<Instruction> rebuilt, Local inputLocal, int key, int mult)
    {
        // (((x * mult) ^ key) + ((uint)x >> 5)) & 0xFFFF
        rebuilt.Add(Instruction.Create(OpCodes.Ldloc, inputLocal));
        rebuilt.Add(Instruction.CreateLdcI4(mult));
        rebuilt.Add(Instruction.Create(OpCodes.Mul));
        rebuilt.Add(Instruction.CreateLdcI4(key));
        rebuilt.Add(Instruction.Create(OpCodes.Xor));
        rebuilt.Add(Instruction.Create(OpCodes.Ldloc, inputLocal));
        rebuilt.Add(Instruction.CreateLdcI4(5));
        rebuilt.Add(Instruction.Create(OpCodes.Shr_Un));
        rebuilt.Add(Instruction.Create(OpCodes.Add));
        rebuilt.Add(Instruction.CreateLdcI4(0xFFFF));
        rebuilt.Add(Instruction.Create(OpCodes.And));
    }

    private static MemberRefUser[] BuildDiversifiedTrapCtors(ModuleDef module) =>
    [
        CreateDefaultExCtor(module, "InvalidOperationException"),
        CreateDefaultExCtor(module, "ArgumentOutOfRangeException"),
        CreateDefaultExCtor(module, "NotSupportedException"),
        CreateDefaultExCtor(module, "FormatException")
    ];

    private static MemberRefUser CreateDefaultExCtor(ModuleDef module, string exName) => new(
        module,
        ".ctor",
        MethodSig.CreateInstance(module.CorLibTypes.Void),
        FrameworkReferences.Type(module, "System", exName));

    private static List<Instruction> BuildRealisticBogusBlock(
        Local stateVar,
        Instruction dispatcher,
        int thisBogusState,
        int realTargetState,
        int otherBogusState,
        MemberRefUser[] trapCtors,
        bool loopBack,
        Random random)
    {
        var block = new List<Instruction>(14);
        var noise = random.Next(0x100, 0x7FFF0000);
        if (loopBack)
        {
            // Realistic unreachable state-machine block: mixes stateVar and transitions to another state via dispatcher.
            var targetState = random.Next(2) == 0 ? realTargetState : otherBogusState;
            block.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
            block.Add(Instruction.CreateLdcI4(noise));
            block.Add(Instruction.Create(OpCodes.Xor));
            block.Add(Instruction.CreateLdcI4(noise ^ thisBogusState ^ targetState));
            block.Add(Instruction.Create(OpCodes.Xor));
            block.Add(Instruction.Create(OpCodes.Stloc, stateVar));
            block.Add(Instruction.Create(OpCodes.Br, dispatcher));
        }
        else
        {
            // Realistic unreachable computation + diversified trap throw.
            block.Add(Instruction.Create(OpCodes.Ldloc, stateVar));
            block.Add(Instruction.CreateLdcI4(noise));
            block.Add(Instruction.Create(OpCodes.Add));
            block.Add(Instruction.Create(OpCodes.Stloc, stateVar));
            block.Add(Instruction.Create(OpCodes.Newobj, trapCtors[random.Next(trapCtors.Length)]));
            block.Add(Instruction.Create(OpCodes.Throw));
        }

        return block;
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

    internal static SortedSet<int> CollectLeaders(IList<Instruction> instructions, int startIndex = 0) =>
        CollectLeaders(instructions, startIndex, instructions.Count);

    internal static SortedSet<int> CollectLeaders(IList<Instruction> instructions, int startIndex, int endIndex)
    {
        var leaders = new SortedSet<int> { startIndex };
        for (var i = startIndex; i < endIndex; i++)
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
                        if (targetIndex >= startIndex && targetIndex < endIndex)
                            leaders.Add(targetIndex);
                        break;
                    }
                    case IList<Instruction> targets:
                        foreach (var target in targets)
                        {
                            if (target == null)
                                continue;
                            var targetIndex = instructions.IndexOf(target);
                            if (targetIndex >= startIndex && targetIndex < endIndex)
                                leaders.Add(targetIndex);
                        }
                        break;
                }

                if (i + 1 < endIndex)
                    leaders.Add(i + 1);
            }
            else if (flow is FlowControl.Return or FlowControl.Throw || instr.OpCode.Code == Code.Jmp)
            {
                if (i + 1 < endIndex)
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
