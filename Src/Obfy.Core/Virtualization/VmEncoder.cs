using System.Buffers.Binary;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.Virtualization;

/// <summary>
/// A virtualized method's encoded bytecode and exact runtime frame dimensions.
/// </summary>
internal sealed record EncodedMethod(
    MethodDef Method,
    byte[] Code,
    int LocalCount,
    int MaxStack,
    VmEhClause[] EhClauses,
    int PrologueInstructionCount = 0);

/// <summary>
/// Encodes eligible CIL into the Obfy VM ISA. Does not mutate method bodies.
/// </summary>
public static class VmEncoder
{
    private readonly record struct InstrEffect(
        int Pop,
        int Push,
        bool Terminal,
        bool ClearsStack,
        Instruction? Target,
        IList<Instruction>? SwitchTargets,
        int Advance);

    private const string IsByRefLikeAttribute = "System.Runtime.CompilerServices.IsByRefLikeAttribute";
    private const string NullableFullName = "System.Nullable`1";

    // Throws on a lone surrogate instead of silently writing U+FFFD, so a literal the VM could not
    // reproduce exactly is detected at encode time.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static IReadOnlyList<MethodDef> Select(IEnumerable<MethodDef> candidates, int maxMethods) =>
        Select(candidates, maxMethods, branchOffsetReserve: null, methodTableReserve: 0);

    internal static IReadOnlyList<MethodDef> Select(
        IEnumerable<MethodDef> candidates,
        int maxMethods,
        Func<MethodDef, int>? branchOffsetReserve,
        int methodTableReserve,
        bool staticDispatchOnly = false)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (maxMethods <= 0)
            return Array.Empty<MethodDef>();

        var ordered = candidates
            .Where(static m => m is not null)
            .OrderByDescending(static m => ComplexityScore(m))
            .ThenBy(static m => m.DeclaringType?.FullName ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static m => m.FullName, StringComparer.Ordinal)
            .ToList();

        var tables = new VmMemberTables();
        var ids = new Dictionary<MethodDef, int>();
        var selected = new List<MethodDef>();
        var selectedSet = new HashSet<MethodDef>();

        bool progress;
        do
        {
            progress = false;
            foreach (var method in ordered)
            {
                if (selected.Count >= maxMethods)
                    break;
                if (selectedSet.Contains(method))
                    continue;
                var reserve = branchOffsetReserve?.Invoke(method) ?? 0;
                if (TryEncode(method, ids, tables, out _, out _, reserve, methodTableReserve, staticDispatchOnly))
                {
                    ids[method] = selected.Count;
                    selected.Add(method);
                    selectedSet.Add(method);
                    progress = true;
                }
            }
        }
        while (staticDispatchOnly && progress && selected.Count < maxMethods);

        return selected;
    }

    private static int ComplexityScore(MethodDef method)
    {
        var body = method.Body;
        if (body is null)
            return 0;

        var instructions = body.Instructions;
        var branchCount = 0;
        for (var i = 0; i < instructions.Count; i++)
        {
            var flow = instructions[i].OpCode.FlowControl;
            if (flow is FlowControl.Branch or FlowControl.Cond_Branch)
                branchCount++;
        }

        return instructions.Count + 4 * branchCount;
    }

    public static bool TryEncode(
        MethodDef method,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        out byte[] code,
        out string? skipReason) =>
        TryEncode(method, virtualizedIds, tables, out code, out _, out _, out skipReason, branchOffsetReserve: 0, methodTableReserve: 0);

    internal static bool TryEncode(
        MethodDef method,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        out byte[] code,
        out string? skipReason,
        int branchOffsetReserve,
        int methodTableReserve,
        bool staticDispatchOnly = false) =>
        TryEncode(method, virtualizedIds, tables, out code, out _, out _, out skipReason, branchOffsetReserve, methodTableReserve, staticDispatchOnly);

    internal static bool TryEncode(
        MethodDef method,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        out byte[] code,
        out int localCount,
        out int maxStack,
        out string? skipReason,
        int branchOffsetReserve = 0,
        int methodTableReserve = 0,
        bool staticDispatchOnly = false) =>
        TryEncode(
            method,
            virtualizedIds,
            tables,
            out code,
            out localCount,
            out maxStack,
            out _,
            out skipReason,
            branchOffsetReserve,
            methodTableReserve,
            staticDispatchOnly);

    internal static bool TryEncode(
        MethodDef method,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        out byte[] code,
        out int localCount,
        out int maxStack,
        out VmEhClause[] ehClauses,
        out string? skipReason,
        int branchOffsetReserve = 0,
        int methodTableReserve = 0,
        bool staticDispatchOnly = false) =>
        TryEncode(
            method,
            virtualizedIds,
            tables,
            out code,
            out localCount,
            out maxStack,
            out ehClauses,
            out _,
            out skipReason,
            branchOffsetReserve,
            methodTableReserve,
            staticDispatchOnly);

    internal static bool TryEncode(
        MethodDef method,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        out byte[] code,
        out int localCount,
        out int maxStack,
        out VmEhClause[] ehClauses,
        out int prologueInstructionCount,
        out string? skipReason,
        int branchOffsetReserve = 0,
        int methodTableReserve = 0,
        bool staticDispatchOnly = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(virtualizedIds);
        ArgumentNullException.ThrowIfNull(tables);

        code = Array.Empty<byte>();
        localCount = 0;
        maxStack = 0;
        ehClauses = Array.Empty<VmEhClause>();
        prologueInstructionCount = 0;
        skipReason = null;

        if (method.Body is null || !method.HasBody || method.IsAbstract || method.IsPinvokeImpl
            || method.IsNative || method.IsRuntime)
        {
            skipReason = VmSkipReasons.NoBody;
            return false;
        }

        if (method.IsStaticConstructor)
        {
            skipReason = VmSkipReasons.Constructor;
            return false;
        }

        var startInstrIndex = 0;
        if (method.IsConstructor)
        {
            if (!TrySplitConstructorPrologue(method, out var prologueEndIndex))
            {
                skipReason = VmSkipReasons.Constructor;
                return false;
            }

            prologueInstructionCount = prologueEndIndex + 1;
            startInstrIndex = prologueInstructionCount;
        }

        var body = method.Body;
        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                if (eh.HandlerType is not (ExceptionHandlerType.Catch or ExceptionHandlerType.Finally or ExceptionHandlerType.Fault or ExceptionHandlerType.Filter))
                {
                    skipReason = VmSkipReasons.ExceptionHandlers;
                    return false;
                }

                if (eh.TryStart is null || eh.HandlerStart is null)
                {
                    skipReason = VmSkipReasons.InvalidBytecode;
                    return false;
                }

                if (eh.HandlerType == ExceptionHandlerType.Filter && eh.FilterStart is null)
                {
                    skipReason = VmSkipReasons.InvalidBytecode;
                    return false;
                }

                if (eh.HandlerType == ExceptionHandlerType.Catch)
                {
                    if (eh.CatchType is null)
                    {
                        skipReason = VmSkipReasons.InvalidBytecode;
                        return false;
                    }

                    if (HasOpenGenericParameter(eh.CatchType))
                    {
                        skipReason = VmSkipReasons.Generic;
                        return false;
                    }

                    if (staticDispatchOnly && method.Module is { } ehDest &&
                        !VmStaticDispatchRules.CanStaticDispatchType(eh.CatchType, VmOp.Isinst, ehDest))
                    {
                        skipReason = VmSkipReasons.InaccessibleMember;
                        return false;
                    }
                }
            }
        }

        if (body.MaxStack > VmIsa.MaxEvalStack)
        {
            skipReason = VmSkipReasons.StackTooDeep;
            return false;
        }

        var retSigCheck = method.MethodSig?.RetType;
        if (IsDisallowedOpenGenericSig(retSigCheck))
        {
            skipReason = VmSkipReasons.Generic;
            return false;
        }

        if (IsForbiddenByRef(retSigCheck, allowByRef: false))
        {
            skipReason = VmSkipReasons.ByRef;
            return false;
        }

        if (IsUnsupportedValueType(retSigCheck))
        {
            skipReason = VmSkipReasons.NonPrimitiveValuetype;
            return false;
        }

        foreach (var param in method.Parameters)
        {
            var isGenericRefThis = param.IsHiddenThisParameter && method.DeclaringType is { IsValueType: false };
            if (!isGenericRefThis && IsDisallowedOpenGenericSig(param.Type))
            {
                skipReason = VmSkipReasons.Generic;
                return false;
            }

            if (IsForbiddenByRef(param.Type, allowByRef: true))
            {
                skipReason = VmSkipReasons.ByRef;
                return false;
            }

            if (IsUnsupportedValueType(param.Type))
            {
                skipReason = VmSkipReasons.NonPrimitiveValuetype;
                return false;
            }
        }

        foreach (var local in body.Variables)
        {
            if (IsDisallowedOpenGenericSig(local.Type))
            {
                skipReason = VmSkipReasons.Generic;
                return false;
            }

            if (IsForbiddenByRef(local.Type, allowByRef: true))
            {
                skipReason = VmSkipReasons.ByRef;
                return false;
            }

            if (IsUnsupportedValueType(local.Type))
            {
                skipReason = VmSkipReasons.NonPrimitiveValuetype;
                return false;
            }
        }

        if (method.Parameters.Count > 255 || body.Variables.Count > 256)
        {
            skipReason = VmSkipReasons.IndexOutOfRange;
            return false;
        }

        if (staticDispatchOnly && method.Module is { } destModule)
        {
            if (method.MethodSig?.RetType is { } retSig &&
                !IsDirectOpenGenericVar(retSig) &&
                (!VmStaticDispatchRules.IsAccessibleTypeSig(retSig, destModule) ||
                 !VmStaticDispatchRules.TryClassifyTypeSig(retSig, destModule, out _, out _, out _)))
            {
                skipReason = VmSkipReasons.InaccessibleMember;
                return false;
            }

            foreach (var param in method.Parameters)
            {
                if (!param.IsHiddenThisParameter &&
                    !IsDirectOpenGenericVar(param.Type) &&
                    (!VmStaticDispatchRules.IsAccessibleTypeSig(param.Type, destModule) ||
                     !VmStaticDispatchRules.TryClassifyTypeSig(param.Type, destModule, out _, out _, out _)))
                {
                    skipReason = VmSkipReasons.InaccessibleMember;
                    return false;
                }
            }

            foreach (var local in body.Variables)
            {
                if (!IsDirectOpenGenericVar(local.Type) &&
                    (!VmStaticDispatchRules.IsAccessibleTypeSig(local.Type, destModule) ||
                     !VmStaticDispatchRules.TryClassifyTypeSig(local.Type, destModule, out _, out _, out _)))
                {
                    skipReason = VmSkipReasons.InaccessibleMember;
                    return false;
                }
            }
        }

        var checkpoint = tables.CaptureCheckpoint();
        var buffer = new List<byte>();
        var offsets = new Dictionary<Instruction, int>(body.Instructions.Count);
        var fixups = new List<(int OperandIndex, Instruction Target)>();
        var effects = new List<InstrEffect>(body.Instructions.Count);
        var instrIndices = new Dictionary<Instruction, int>(body.Instructions.Count);
        for (var i = 0; i < body.Instructions.Count; i++)
            instrIndices[body.Instructions[i]] = i;

        for (var i = 0; i < startInstrIndex; i++)
            effects.Add(default);

        var protectedTargets = CollectProtectedTargets(body);
        var blockLeaderTargets = CollectBlockLeaderTargets(body);
        VmOp? lastOp = null;

        // A VM frame starts with every local as int32 zero. Locals of any other type get a typed
        // zero (or initobj for structs) first, so a read before the first store sees the CLR value.
        int maxLocalIndex;
        try
        {
            if (!TryWriteLocalInit(body, method.Module, tables, buffer, out maxLocalIndex, out var initReason))
            {
                skipReason = initReason;
                tables.Rollback(checkpoint);
                return false;
            }
        }
        catch (VmMemberTableOverflowException)
        {
            skipReason = VmSkipReasons.IndexOutOfRange;
            tables.Rollback(checkpoint);
            return false;
        }

        var peakStack = buffer.Count > 0 ? 1 : 0;
        var prevCouldFallThrough = buffer.Count > 0;
        var lastSyncOffset = -1;

        for (var idx = startInstrIndex; idx < body.Instructions.Count; idx++)
        {
            var instr = body.Instructions[idx];
            if (prevCouldFallThrough && blockLeaderTargets.Contains(instr) && buffer.Count != lastSyncOffset)
            {
                buffer.Add((byte)VmOp.SyncRoll);
                lastSyncOffset = buffer.Count;
            }

            var startOffset = buffer.Count;
            offsets[instr] = startOffset;

            var codeName = instr.OpCode.Code;
            if (codeName is Code.Nop or Code.Unaligned)
            {
                effects.Add(new InstrEffect(0, 0, Terminal: false, ClearsStack: false, Target: null, SwitchTargets: null, Advance: 1));
                prevCouldFallThrough = true;
                continue;
            }

            if (codeName is Code.Volatile)
            {
                skipReason = VmSkipReasons.UnsupportedOpcode;
                tables.Rollback(checkpoint);
                return false;
            }

            if (TryFuseSuperop(
                    body.Instructions,
                    idx,
                    protectedTargets,
                    buffer,
                    out var fusedConsumed,
                    out var fusedPop,
                    out var fusedPush,
                    out var fusedTarget,
                    out var fusedOp,
                    out var fusedMaxLocal))
            {
                lastOp = fusedOp;
                if (fusedMaxLocal > maxLocalIndex)
                    maxLocalIndex = fusedMaxLocal;
                if (fusedTarget is not null)
                    fixups.Add((buffer.Count - 2, fusedTarget));
                effects.Add(new InstrEffect(fusedPop, fusedPush, Terminal: false, ClearsStack: false, fusedTarget, SwitchTargets: null, fusedConsumed));
                for (var k = 1; k < fusedConsumed; k++)
                {
                    offsets[body.Instructions[idx + k]] = startOffset;
                    effects.Add(default);
                }

                prevCouldFallThrough = true;
                idx += fusedConsumed - 1;
                continue;
            }

            if (codeName == Code.Constrained)
            {
                bool constrainedWritten;
                int constrainedPop, constrainedPush;
                string? constrainedReason;
                try
                {
                    constrainedWritten = TryWriteConstrainedCallvirt(
                        body.Instructions,
                        idx,
                        protectedTargets,
                        method,
                        tables,
                        buffer,
                        staticDispatchOnly,
                        out constrainedPop,
                        out constrainedPush,
                        out constrainedReason);
                }
                catch (VmMemberTableOverflowException)
                {
                    skipReason = VmSkipReasons.IndexOutOfRange;
                    tables.Rollback(checkpoint);
                    return false;
                }

                if (!constrainedWritten)
                {
                    skipReason = constrainedReason;
                    tables.Rollback(checkpoint);
                    return false;
                }

                lastOp = VmOp.CallvirtConstrained;
                effects.Add(new InstrEffect(
                    constrainedPop,
                    constrainedPush,
                    Terminal: false,
                    ClearsStack: false,
                    Target: null,
                    SwitchTargets: null,
                    Advance: 2));
                offsets[body.Instructions[idx + 1]] = startOffset;
                prevCouldFallThrough = true;
                effects.Add(default);
                idx++;
                continue;
            }

            bool written;
            int pop, push;
            bool terminal;
            bool clearsStack;
            Instruction? target;
            IList<Instruction>? switchTargets;
            string? writeReason;
            VmOp op;
            try
            {
                written = TryWrite(
                    instr,
                    idx,
                    instrIndices,
                    method,
                    virtualizedIds,
                    tables,
                    buffer,
                    staticDispatchOnly,
                    out pop,
                    out push,
                    out terminal,
                    out clearsStack,
                    out target,
                    out switchTargets,
                    out writeReason,
                    out op);
            }
            catch (VmMemberTableOverflowException)
            {
                // The u16 member index cannot address another entry: skip this method, not the pass.
                skipReason = VmSkipReasons.IndexOutOfRange;
                tables.Rollback(checkpoint);
                return false;
            }

            if (!written)
            {
                skipReason = writeReason;
                tables.Rollback(checkpoint);
                return false;
            }

            lastOp = op;
            if (op is VmOp.Ldloc or VmOp.Stloc or VmOp.Ldloca)
            {
                var localIndex = buffer[^1];
                if (localIndex > maxLocalIndex)
                    maxLocalIndex = localIndex;
            }

            if (target is not null)
                fixups.Add((buffer.Count - 2, target));

            if (switchTargets is not null)
            {
                var tableStart = buffer.Count - switchTargets.Count * 2;
                for (var k = 0; k < switchTargets.Count; k++)
                    fixups.Add((tableStart + k * 2, switchTargets[k]));
            }

            effects.Add(new InstrEffect(pop, push, terminal, clearsStack, target, switchTargets, Advance: 1));
            prevCouldFallThrough = !terminal;
        }

        // Fixed-point BFS over all reachable instructions (plus EH handler/filter entry points) so
        // backward-branched loops and catch/filter/finally handlers are measured in peakStack.
        var heightAt = new Dictionary<int, int>(body.Instructions.Count);
        var queue = new Queue<int>();
        if (effects.Count > startInstrIndex)
        {
            heightAt[startInstrIndex] = 0;
            queue.Enqueue(startInstrIndex);
        }

        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                if (!instrIndices.TryGetValue(eh.HandlerStart!, out var handlerIdx))
                {
                    skipReason = VmSkipReasons.InvalidBytecode;
                    tables.Rollback(checkpoint);
                    return false;
                }

                var entryHeight = eh.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter ? 1 : 0;
                if (!PropagateHeight(heightAt, queue, handlerIdx, entryHeight))
                {
                    skipReason = VmSkipReasons.StackHeightMismatch;
                    tables.Rollback(checkpoint);
                    return false;
                }

                if (eh.HandlerType == ExceptionHandlerType.Filter)
                {
                    if (!instrIndices.TryGetValue(eh.FilterStart!, out var filterIdx))
                    {
                        skipReason = VmSkipReasons.InvalidBytecode;
                        tables.Rollback(checkpoint);
                        return false;
                    }

                    if (!PropagateHeight(heightAt, queue, filterIdx, 1))
                    {
                        skipReason = VmSkipReasons.StackHeightMismatch;
                        tables.Rollback(checkpoint);
                        return false;
                    }
                }
            }
        }

        while (queue.Count > 0)
        {
            var idx = queue.Dequeue();
            var current = heightAt[idx];
            var effect = effects[idx];
            if (current > peakStack)
                peakStack = current;

            int next;
            if (effect.ClearsStack)
            {
                next = 0;
            }
            else
            {
                next = current - effect.Pop + effect.Push;
                if (current < effect.Pop || next < 0)
                {
                    skipReason = VmSkipReasons.StackHeightMismatch;
                    tables.Rollback(checkpoint);
                    return false;
                }
            }

            if (next > peakStack)
                peakStack = next;

            if (effect.Target is not null)
            {
                if (!instrIndices.TryGetValue(effect.Target, out var targetIdx))
                {
                    skipReason = VmSkipReasons.InvalidBytecode;
                    tables.Rollback(checkpoint);
                    return false;
                }

                if (!PropagateHeight(heightAt, queue, targetIdx, next))
                {
                    skipReason = VmSkipReasons.StackHeightMismatch;
                    tables.Rollback(checkpoint);
                    return false;
                }
            }

            if (effect.SwitchTargets is not null)
            {
                for (var k = 0; k < effect.SwitchTargets.Count; k++)
                {
                    if (!instrIndices.TryGetValue(effect.SwitchTargets[k], out var targetIdx))
                    {
                        skipReason = VmSkipReasons.InvalidBytecode;
                        tables.Rollback(checkpoint);
                        return false;
                    }

                    if (!PropagateHeight(heightAt, queue, targetIdx, next))
                    {
                        skipReason = VmSkipReasons.StackHeightMismatch;
                        tables.Rollback(checkpoint);
                        return false;
                    }
                }
            }

            if (!effect.Terminal && idx + effect.Advance < effects.Count)
            {
                if (!PropagateHeight(heightAt, queue, idx + effect.Advance, next))
                {
                    skipReason = VmSkipReasons.StackHeightMismatch;
                    tables.Rollback(checkpoint);
                    return false;
                }
            }
        }

        if (peakStack > VmIsa.MaxEvalStack)
        {
            skipReason = VmSkipReasons.StackTooDeep;
            tables.Rollback(checkpoint);
            return false;
        }

        foreach (var (operandIndex, target) in fixups)
        {
            if (!offsets.TryGetValue(target, out var dest))
            {
                skipReason = VmSkipReasons.InvalidBytecode;
                tables.Rollback(checkpoint);
                return false;
            }

            if (dest > ushort.MaxValue - branchOffsetReserve)
            {
                skipReason = VmSkipReasons.IndexOutOfRange;
                tables.Rollback(checkpoint);
                return false;
            }

            WriteU16At(buffer, operandIndex, (ushort)dest);
        }

        if (lastOp is not (VmOp.Ret or VmOp.Throw or VmOp.Br or VmOp.Endfinally or VmOp.Endfilter or VmOp.Rethrow or VmOp.Leave))
        {
            skipReason = VmSkipReasons.InvalidBytecode;
            tables.Rollback(checkpoint);
            return false;
        }

        if (body.HasExceptionHandlers)
        {
            if (buffer.Count > ushort.MaxValue - branchOffsetReserve)
            {
                skipReason = VmSkipReasons.IndexOutOfRange;
                tables.Rollback(checkpoint);
                return false;
            }

            var clauses = new VmEhClause[body.ExceptionHandlers.Count];
            try
            {
                for (var i = 0; i < body.ExceptionHandlers.Count; i++)
                {
                    var eh = body.ExceptionHandlers[i];
                    if (!offsets.TryGetValue(eh.TryStart!, out var tryStart) ||
                        !offsets.TryGetValue(eh.HandlerStart!, out var handlerStart))
                    {
                        skipReason = VmSkipReasons.InvalidBytecode;
                        tables.Rollback(checkpoint);
                        return false;
                    }

                    int tryEnd;
                    if (eh.TryEnd is null)
                    {
                        tryEnd = buffer.Count;
                    }
                    else if (!offsets.TryGetValue(eh.TryEnd, out tryEnd))
                    {
                        skipReason = VmSkipReasons.InvalidBytecode;
                        tables.Rollback(checkpoint);
                        return false;
                    }

                    int handlerEnd;
                    if (eh.HandlerEnd is null)
                    {
                        handlerEnd = buffer.Count;
                    }
                    else if (!offsets.TryGetValue(eh.HandlerEnd, out handlerEnd))
                    {
                        skipReason = VmSkipReasons.InvalidBytecode;
                        tables.Rollback(checkpoint);
                        return false;
                    }

                    if (tryStart >= tryEnd || handlerStart >= handlerEnd)
                    {
                        skipReason = VmSkipReasons.InvalidBytecode;
                        tables.Rollback(checkpoint);
                        return false;
                    }

                    if (tryEnd > ushort.MaxValue - branchOffsetReserve ||
                        handlerEnd > ushort.MaxValue - branchOffsetReserve)
                    {
                        skipReason = VmSkipReasons.IndexOutOfRange;
                        tables.Rollback(checkpoint);
                        return false;
                    }

                    var kind = eh.HandlerType switch
                    {
                        ExceptionHandlerType.Catch => VmEhClause.KindCatch,
                        ExceptionHandlerType.Finally => VmEhClause.KindFinally,
                        ExceptionHandlerType.Fault => VmEhClause.KindFault,
                        ExceptionHandlerType.Filter => VmEhClause.KindFilter,
                        _ => (byte)0xFF
                    };
                    ushort catchTypeIdx;
                    if (eh.HandlerType == ExceptionHandlerType.Catch)
                    {
                        catchTypeIdx = tables.AddType(eh.CatchType!);
                    }
                    else if (eh.HandlerType == ExceptionHandlerType.Filter)
                    {
                        if (!offsets.TryGetValue(eh.FilterStart!, out var filterStart) ||
                            filterStart >= handlerStart ||
                            filterStart > ushort.MaxValue - branchOffsetReserve)
                        {
                            skipReason = VmSkipReasons.InvalidBytecode;
                            tables.Rollback(checkpoint);
                            return false;
                        }
                        catchTypeIdx = (ushort)filterStart;
                    }
                    else
                    {
                        catchTypeIdx = VmEhClause.NoCatchType;
                    }
                    clauses[i] = new VmEhClause(
                        (ushort)tryStart,
                        (ushort)tryEnd,
                        (ushort)handlerStart,
                        (ushort)handlerEnd,
                        kind,
                        catchTypeIdx);
                }
            }
            catch (VmMemberTableOverflowException)
            {
                skipReason = VmSkipReasons.IndexOutOfRange;
                tables.Rollback(checkpoint);
                return false;
            }

            ehClauses = clauses;
        }

        if (methodTableReserve > 0 && tables.Methods.Count > (ushort.MaxValue + 1) - methodTableReserve)
        {
            skipReason = VmSkipReasons.IndexOutOfRange;
            tables.Rollback(checkpoint);
            return false;
        }

        code = buffer.ToArray();
        localCount = maxLocalIndex < 0 ? 0 : Math.Min(256, maxLocalIndex + 1);
        maxStack = peakStack;
        skipReason = null;
        return true;
    }

    private static HashSet<Instruction> CollectBlockLeaderTargets(CilBody body)
    {
        var leaders = new HashSet<Instruction>();
        for (var i = 0; i < body.Instructions.Count; i++)
        {
            var operand = body.Instructions[i].Operand;
            if (operand is Instruction target)
            {
                leaders.Add(target);
            }
            else if (operand is IList<Instruction> targets)
            {
                for (var k = 0; k < targets.Count; k++)
                {
                    if (targets[k] is not null)
                        leaders.Add(targets[k]);
                }
            }
        }

        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                if (eh.TryStart is not null) leaders.Add(eh.TryStart);
                if (eh.HandlerStart is not null) leaders.Add(eh.HandlerStart);
                if (eh.FilterStart is not null) leaders.Add(eh.FilterStart);
            }
        }

        return leaders;
    }

    private static bool TrySplitConstructorPrologue(MethodDef method, out int prologueEndIndex)
    {
        prologueEndIndex = -1;
        if (!method.IsConstructor || method.IsStaticConstructor || method.DeclaringType is null)
            return false;
        if (method.DeclaringType.IsValueType)
            return false;

        var body = method.Body;
        if (body is null || body.Instructions.Count < 4)
            return false;

        var instrs = body.Instructions;
        var declType = method.DeclaringType;
        var baseType = declType.BaseType;
        var callIdx = -1;
        for (var i = 0; i < instrs.Count; i++)
        {
            var instr = instrs[i];
            var code = instr.OpCode.Code;
            // Disallow branches or local accesses inside the constructor prologue so cloning the prologue
            // into the stub never collides with stub locals or internal branch targets.
            if (instr.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Throw or FlowControl.Return)
                return false;
            if (code is Code.Ldloc or Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3
                or Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3
                or Code.Ldloca or Code.Ldloca_S)
            {
                return false;
            }

            if (code == Code.Call && instr.Operand is IMethod called && called.Name == ".ctor" &&
                (ReferenceEquals(called.DeclaringType, declType) ||
                 (baseType is not null && string.Equals(called.DeclaringType?.FullName, baseType.FullName, StringComparison.Ordinal)) ||
                 string.Equals(called.DeclaringType?.FullName, declType.FullName, StringComparison.Ordinal)))
            {
                callIdx = i;
                break;
            }
        }

        if (callIdx < 1 || callIdx >= instrs.Count - 1)
            return false;

        // Require at least one meaningful instruction after the base/this constructor call (skip empty ctors).
        var hasBodyAfter = false;
        for (var i = callIdx + 1; i < instrs.Count; i++)
        {
            if (instrs[i].OpCode.Code is not (Code.Nop or Code.Ret))
            {
                hasBodyAfter = true;
                break;
            }
        }

        if (!hasBodyAfter)
            return false;

        // Verify no branch after callIdx targets an instruction in [0..callIdx], and no EH clause overlaps [0..callIdx].
        var prologueSet = new HashSet<Instruction>();
        for (var i = 0; i <= callIdx; i++)
            prologueSet.Add(instrs[i]);

        for (var i = callIdx + 1; i < instrs.Count; i++)
        {
            var op = instrs[i].Operand;
            if (op is Instruction target && prologueSet.Contains(target))
                return false;
            if (op is IList<Instruction> targets)
            {
                for (var k = 0; k < targets.Count; k++)
                {
                    if (targets[k] is not null && prologueSet.Contains(targets[k]))
                        return false;
                }
            }
        }

        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                if ((eh.TryStart is not null && prologueSet.Contains(eh.TryStart)) ||
                    (eh.TryEnd is not null && prologueSet.Contains(eh.TryEnd)) ||
                    (eh.HandlerStart is not null && prologueSet.Contains(eh.HandlerStart)) ||
                    (eh.HandlerEnd is not null && prologueSet.Contains(eh.HandlerEnd)) ||
                    (eh.FilterStart is not null && prologueSet.Contains(eh.FilterStart)))
                {
                    return false;
                }
            }
        }

        prologueEndIndex = callIdx;
        return true;
    }

    private static bool IsDirectOpenGenericVar(TypeSig? sig)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is ByRefSig byRef)
            sig = byRef.Next?.RemovePinnedAndModifiers();
        return sig is GenericVar or GenericMVar;
    }

    private static bool IsDisallowedOpenGenericSig(TypeSig? sig)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is ByRefSig byRef)
            sig = byRef.Next?.RemovePinnedAndModifiers();
        if (sig is null)
            return false;
        // Direct T / !!0 parameters, returns, and locals are boxed/unboxed cleanly in the stub.
        // Compound open-generic types (e.g. List<T>, KeyValuePair<T, U>, T[]) stay skipped.
        if (sig is GenericVar or GenericMVar)
            return false;
        return VmStaticDispatchRules.HasOpenGenericSig(sig);
    }

    private static HashSet<Instruction> CollectProtectedTargets(CilBody body)
    {
        var protectedTargets = new HashSet<Instruction>();
        for (var i = 0; i < body.Instructions.Count; i++)
        {
            var operand = body.Instructions[i].Operand;
            if (operand is Instruction target)
            {
                protectedTargets.Add(target);
            }
            else if (operand is IList<Instruction> targets)
            {
                for (var k = 0; k < targets.Count; k++)
                {
                    if (targets[k] is not null)
                        protectedTargets.Add(targets[k]);
                }
            }
        }

        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                if (eh.TryStart is not null) protectedTargets.Add(eh.TryStart);
                if (eh.TryEnd is not null) protectedTargets.Add(eh.TryEnd);
                if (eh.HandlerStart is not null) protectedTargets.Add(eh.HandlerStart);
                if (eh.HandlerEnd is not null) protectedTargets.Add(eh.HandlerEnd);
                if (eh.FilterStart is not null) protectedTargets.Add(eh.FilterStart);
            }
        }

        return protectedTargets;
    }

    private static bool TryFuseSuperop(
        IList<Instruction> instructions,
        int idx,
        HashSet<Instruction> protectedTargets,
        List<byte> buffer,
        out int consumed,
        out int pop,
        out int push,
        out Instruction? target,
        out VmOp op,
        out int maxLocal)
    {
        consumed = 0;
        pop = 0;
        push = 0;
        target = null;
        op = default;
        maxLocal = -1;

        var remaining = instructions.Count - idx;
        var i0 = instructions[idx];

        if (remaining >= 4 && NoProtectedInside(instructions, idx, 4, protectedTargets))
        {
            if (TryReadLdloc(i0, out var loc) && loc is >= 0 and <= 255
                && TryReadLdcI4(instructions[idx + 1], out var incImm) && incImm == 1
                && instructions[idx + 2].OpCode.Code == Code.Add
                && TryReadStloc(instructions[idx + 3], out var stLoc) && stLoc == loc)
            {
                buffer.Add((byte)VmOp.LdlocIncStloc);
                buffer.Add((byte)loc);
                consumed = 4;
                op = VmOp.LdlocIncStloc;
                maxLocal = loc;
                return true;
            }
        }

        if (remaining >= 3 && NoProtectedInside(instructions, idx, 3, protectedTargets))
        {
            var i1 = instructions[idx + 1];
            var i2 = instructions[idx + 2];

            if (i2.OpCode.Code == Code.Add)
            {
                if (TryReadLdarg(i0, out var a0) && a0 == 0
                    && TryReadLdarg(i1, out var a1) && a1 == 1)
                {
                    buffer.Add((byte)VmOp.Ldarg0Ldarg1Add);
                    consumed = 3;
                    push = 1;
                    op = VmOp.Ldarg0Ldarg1Add;
                    return true;
                }

                if (TryReadLdloc(i0, out var locA) && locA is >= 0 and <= 255
                    && TryReadLdloc(i1, out var locB) && locB is >= 0 and <= 255)
                {
                    buffer.Add((byte)VmOp.LdlocLdlocAdd);
                    buffer.Add((byte)locA);
                    buffer.Add((byte)locB);
                    consumed = 3;
                    push = 1;
                    op = VmOp.LdlocLdlocAdd;
                    maxLocal = Math.Max(locA, locB);
                    return true;
                }

                if (TryReadLdloc(i0, out var loc) && loc is >= 0 and <= 255
                    && TryReadLdcI4(i1, out var imm) && IsSmallSuperopImm(imm))
                {
                    buffer.Add((byte)VmOp.LdlocLdcI4Add);
                    buffer.Add((byte)loc);
                    WriteI32(buffer, imm);
                    consumed = 3;
                    push = 1;
                    op = VmOp.LdlocLdcI4Add;
                    maxLocal = loc;
                    return true;
                }

                if (TryReadLdarg(i0, out var arg) && arg is >= 0 and <= 255
                    && TryReadLdcI4(i1, out var argImm) && IsSmallSuperopImm(argImm))
                {
                    buffer.Add((byte)VmOp.LdargLdcI4Add);
                    buffer.Add((byte)arg);
                    WriteI32(buffer, argImm);
                    consumed = 3;
                    push = 1;
                    op = VmOp.LdargLdcI4Add;
                    return true;
                }
            }

            if (i2.OpCode.Code is Code.Blt or Code.Blt_S && i2.Operand is Instruction bltTarget)
            {
                if (TryReadLdloc(i0, out var locA) && locA is >= 0 and <= 255
                    && TryReadLdloc(i1, out var locB) && locB is >= 0 and <= 255)
                {
                    buffer.Add((byte)VmOp.LdlocLdlocBlt);
                    buffer.Add((byte)locA);
                    buffer.Add((byte)locB);
                    WriteU16(buffer, 0);
                    consumed = 3;
                    target = bltTarget;
                    op = VmOp.LdlocLdlocBlt;
                    maxLocal = Math.Max(locA, locB);
                    return true;
                }

                if (TryReadLdloc(i0, out var loc) && loc is >= 0 and <= 255
                    && TryReadLdcI4(i1, out var bltImm) && IsSmallSuperopImm(bltImm))
                {
                    buffer.Add((byte)VmOp.LdlocLdcI4Blt);
                    buffer.Add((byte)loc);
                    WriteI32(buffer, bltImm);
                    WriteU16(buffer, 0);
                    consumed = 3;
                    target = bltTarget;
                    op = VmOp.LdlocLdcI4Blt;
                    maxLocal = loc;
                    return true;
                }
            }
        }

        if (remaining >= 2 && NoProtectedInside(instructions, idx, 2, protectedTargets))
        {
            if (TryReadLdcI4(i0, out var imm) && IsSmallSuperopImm(imm)
                && TryReadStloc(instructions[idx + 1], out var loc) && loc is >= 0 and <= 255)
            {
                buffer.Add((byte)VmOp.LdcI4Stloc);
                WriteI32(buffer, imm);
                buffer.Add((byte)loc);
                consumed = 2;
                op = VmOp.LdcI4Stloc;
                maxLocal = loc;
                return true;
            }
        }

        return false;
    }

    private static bool NoProtectedInside(
        IList<Instruction> instructions,
        int start,
        int count,
        HashSet<Instruction> protectedTargets)
    {
        for (var k = 1; k < count; k++)
        {
            if (protectedTargets.Contains(instructions[start + k]))
                return false;
        }

        return true;
    }

    private static bool IsSmallSuperopImm(int value) => value is >= sbyte.MinValue and <= sbyte.MaxValue;
    private static bool IsTrivialInt32(int value) => value is >= -1 and <= 1;
    private static bool IsTrivialInt64(long value) => value is >= -1L and <= 1L;
    private static bool IsTrivialSingle(float value, int bits) => bits == 0 || value == 1.0f || value == -1.0f;
    private static bool IsTrivialDouble(double value, long bits) => bits == 0L || value == 1.0d || value == -1.0d;

    private static bool IsInstructionInsideHandler(
        IList<ExceptionHandler> handlers,
        Dictionary<Instruction, int> instrIndices,
        int instrCount,
        int idx,
        bool wantCatch)
    {
        foreach (var eh in handlers)
        {
            var matchesKind = wantCatch
                ? eh.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter
                : eh.HandlerType is ExceptionHandlerType.Finally or ExceptionHandlerType.Fault;
            if (!matchesKind || eh.HandlerStart is null || !instrIndices.TryGetValue(eh.HandlerStart, out var start))
                continue;
            var end = eh.HandlerEnd is not null && instrIndices.TryGetValue(eh.HandlerEnd, out var endIdx)
                ? endIdx
                : instrCount;
            if (idx >= start && idx < end)
                return true;
        }

        return false;
    }

    private static bool IsInstructionInsideFilter(
        IList<ExceptionHandler> handlers,
        Dictionary<Instruction, int> instrIndices,
        int idx)
    {
        foreach (var eh in handlers)
        {
            if (eh.HandlerType != ExceptionHandlerType.Filter ||
                eh.FilterStart is null ||
                eh.HandlerStart is null ||
                !instrIndices.TryGetValue(eh.FilterStart, out var start) ||
                !instrIndices.TryGetValue(eh.HandlerStart, out var end))
            {
                continue;
            }

            if (idx >= start && idx < end)
                return true;
        }

        return false;
    }

    private static bool HasGenericDeclaringType(TypeDef? type)
    {
        for (var cur = type; cur is not null; cur = cur.DeclaringType)
        {
            if (cur.HasGenericParameters)
                return true;
        }

        return false;
    }

    private static bool HasOpenGenericParameter(ITypeDefOrRef type) =>
        VmStaticDispatchRules.HasOpenGenericParameter(type);

    private static bool PropagateHeight(Dictionary<int, int> heightAt, Queue<int> queue, int targetIdx, int next)
    {
        if (heightAt.TryGetValue(targetIdx, out var existing))
            return existing == next;
        heightAt[targetIdx] = next;
        queue.Enqueue(targetIdx);
        return true;
    }

    private static bool TryWrite(
        Instruction instr,
        int instrIndex,
        Dictionary<Instruction, int> instrIndices,
        MethodDef method,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        List<byte> buffer,
        bool staticDispatchOnly,
        out int pop,
        out int push,
        out bool terminal,
        out bool clearsStack,
        out Instruction? target,
        out IList<Instruction>? switchTargets,
        out string? skipReason,
        out VmOp op)
    {
        pop = 0;
        push = 0;
        terminal = false;
        clearsStack = false;
        target = null;
        switchTargets = null;
        skipReason = null;
        op = default;
        var codeName = instr.OpCode.Code;

        if (TryReadLdcI4(instr, out var i4))
        {
            if (IsTrivialInt32(i4))
                return WriteSimple(buffer, VmOp.LdcI4, 0, 1, out pop, out push, out op, WriteI32Action(i4));
            var poolIdx = tables.AddConstant(i4);
            return WriteSimple(buffer, VmOp.LdcI4Pool, 0, 1, out pop, out push, out op, b => WriteU16(b, poolIdx));
        }

        if (codeName is Code.Ldc_I8)
        {
            if (!TryReadI8(instr, out var i8))
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
            if (IsTrivialInt64(i8))
                return WriteSimple(buffer, VmOp.LdcI8, 0, 1, out pop, out push, out op, b => WriteI64(b, i8));
            var poolIdx = tables.AddConstant(i8);
            return WriteSimple(buffer, VmOp.LdcI8Pool, 0, 1, out pop, out push, out op, b => WriteU16(b, poolIdx));
        }

        if (codeName is Code.Ldc_R4)
        {
            if (!TryReadR4(instr, out var r4))
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
            var bits32 = BitConverter.SingleToInt32Bits(r4);
            if (IsTrivialSingle(r4, bits32))
                return WriteSimple(buffer, VmOp.LdcR4, 0, 1, out pop, out push, out op, b => WriteI32(b, bits32));
            var poolIdx = tables.AddConstant(bits32);
            return WriteSimple(buffer, VmOp.LdcR4Pool, 0, 1, out pop, out push, out op, b => WriteU16(b, poolIdx));
        }

        if (codeName is Code.Ldc_R8)
        {
            if (!TryReadR8(instr, out var r8))
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
            var bits64 = BitConverter.DoubleToInt64Bits(r8);
            if (IsTrivialDouble(r8, bits64))
                return WriteSimple(buffer, VmOp.LdcR8, 0, 1, out pop, out push, out op, b => WriteI64(b, bits64));
            var poolIdx = tables.AddConstant(bits64);
            return WriteSimple(buffer, VmOp.LdcR8Pool, 0, 1, out pop, out push, out op, b => WriteU16(b, poolIdx));
        }

        if (codeName is Code.Ldnull)
            return WriteSimple(buffer, VmOp.Ldnull, 0, 1, out pop, out push, out op);

        if (codeName is Code.Ldstr)
        {
            var text = instr.Operand switch
            {
                string s => s,
                UTF8String utf => utf.String,
                _ => null
            };
            if (text is null)
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);

            byte[] utf8;
            try
            {
                utf8 = StrictUtf8.GetBytes(text);
            }
            catch (EncoderFallbackException)
            {
                // A lone surrogate has no UTF-8 form; the VM would materialize U+FFFD instead.
                return Fail(VmSkipReasons.InvalidStringLiteral, out skipReason);
            }

            if (text.Length == 0)
            {
                buffer.Add((byte)VmOp.Ldstr);
                WriteU16(buffer, 0);
                pop = 0;
                push = 1;
                op = VmOp.Ldstr;
                return true;
            }

            var poolIdx = tables.AddString(text, utf8);
            buffer.Add((byte)VmOp.LdstrPool);
            WriteU16(buffer, poolIdx);
            pop = 0;
            push = 1;
            op = VmOp.LdstrPool;
            return true;
        }

        if (TryReadLdarg(instr, out var arg))
        {
            if (arg is < 0 or > 255)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);
            return WriteIndex(buffer, VmOp.Ldarg, arg, 0, 1, out pop, out push, out op);
        }

        if (TryReadStarg(instr, out arg))
        {
            if (arg is < 0 or > 255)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);
            return WriteIndex(buffer, VmOp.Starg, arg, 1, 0, out pop, out push, out op);
        }

        if (TryReadLdloc(instr, out var loc))
        {
            if (loc is < 0 or > 255)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);
            return WriteIndex(buffer, VmOp.Ldloc, loc, 0, 1, out pop, out push, out op);
        }

        if (TryReadLdloca(instr, out loc))
        {
            if (loc is < 0 or > 255)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);
            return WriteIndex(buffer, VmOp.Ldloca, loc, 0, 1, out pop, out push, out op);
        }

        if (TryReadLdarga(instr, out arg))
        {
            if (arg is < 0 or > 255)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);
            return WriteIndex(buffer, VmOp.Ldarga, arg, 0, 1, out pop, out push, out op);
        }

        if (TryReadStloc(instr, out loc))
        {
            if (loc is < 0 or > 255)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);
            return WriteIndex(buffer, VmOp.Stloc, loc, 1, 0, out pop, out push, out op);
        }

        if (TryBranch(codeName, out op, out pop, out terminal))
        {
            if (instr.Operand is not Instruction dest)
                return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
            buffer.Add((byte)op);
            WriteU16(buffer, 0);
            target = dest;
            push = 0;
            return true;
        }

        if (codeName is Code.Leave or Code.Leave_S)
        {
            if (instr.Operand is not Instruction leaveTarget)
                return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
            buffer.Add((byte)VmOp.Leave);
            WriteU16(buffer, 0);
            target = leaveTarget;
            pop = 0;
            push = 0;
            terminal = true;
            clearsStack = true;
            op = VmOp.Leave;
            return true;
        }

        if (codeName is Code.Switch)
        {
            if (instr.Operand is not IList<Instruction> targets)
                return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
            if (targets.Count > ushort.MaxValue)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);
            for (var k = 0; k < targets.Count; k++)
            {
                if (targets[k] is null)
                    return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
            }

            buffer.Add((byte)VmOp.Switch);
            WriteU16(buffer, (ushort)targets.Count);
            for (var k = 0; k < targets.Count; k++)
                WriteU16(buffer, 0);
            switchTargets = targets;
            pop = 1;
            push = 0;
            op = VmOp.Switch;
            return true;
        }

        if (TryBinary(codeName, out op))
            return WriteSimple(buffer, op, 2, 1, out pop, out push, out op);

        if (TryUnary(codeName, out op))
            return WriteSimple(buffer, op, 1, 1, out pop, out push, out op);

        switch (codeName)
        {
            case Code.Dup:
                return WriteSimple(buffer, VmOp.Dup, 0, 1, out pop, out push, out op);
            case Code.Pop:
                return WriteSimple(buffer, VmOp.Pop, 1, 0, out pop, out push, out op);
            case Code.Ldlen:
                return WriteSimple(buffer, VmOp.Ldlen, 1, 1, out pop, out push, out op);
            case Code.Throw:
                buffer.Add((byte)VmOp.Throw);
                pop = 1;
                push = 0;
                terminal = true;
                op = VmOp.Throw;
                return true;
            case Code.Rethrow:
                if (!method.Body.HasExceptionHandlers ||
                    !IsInstructionInsideHandler(method.Body.ExceptionHandlers, instrIndices, method.Body.Instructions.Count, instrIndex, wantCatch: true))
                {
                    return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
                }

                buffer.Add((byte)VmOp.Rethrow);
                pop = 0;
                push = 0;
                terminal = true;
                op = VmOp.Rethrow;
                return true;
            case Code.Endfinally:
                if (!method.Body.HasExceptionHandlers ||
                    !IsInstructionInsideHandler(method.Body.ExceptionHandlers, instrIndices, method.Body.Instructions.Count, instrIndex, wantCatch: false))
                {
                    return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
                }

                buffer.Add((byte)VmOp.Endfinally);
                pop = 0;
                push = 0;
                terminal = true;
                op = VmOp.Endfinally;
                return true;
            case Code.Endfilter:
                if (!method.Body.HasExceptionHandlers ||
                    !IsInstructionInsideFilter(method.Body.ExceptionHandlers, instrIndices, instrIndex))
                {
                    return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
                }

                buffer.Add((byte)VmOp.Endfilter);
                pop = 1;
                push = 0;
                terminal = true;
                clearsStack = true;
                op = VmOp.Endfilter;
                return true;
            case Code.Ret:
                buffer.Add((byte)VmOp.Ret);
                pop = ReturnsVoid(method) ? 0 : 1;
                push = 0;
                terminal = true;
                op = VmOp.Ret;
                return true;
            case Code.Call:
                return TryWriteCall(instr, method, virtualizedIds, tables, isCallvirt: false, staticDispatchOnly, buffer,
                    out pop, out push, out skipReason, out op);
            case Code.Callvirt:
                return TryWriteCall(instr, method, virtualizedIds, tables, isCallvirt: true, staticDispatchOnly, buffer,
                    out pop, out push, out skipReason, out op);
            case Code.Newobj:
                return TryWriteNewobj(instr, method.Module, tables, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Ldfld:
                return TryWriteField(instr, method.Module, tables, VmOp.Ldfld, 1, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Stfld:
                return TryWriteField(instr, method.Module, tables, VmOp.Stfld, 2, 0, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Ldsfld:
                return TryWriteField(instr, method.Module, tables, VmOp.Ldsfld, 0, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Stsfld:
                return TryWriteField(instr, method.Module, tables, VmOp.Stsfld, 1, 0, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Box:
                return TryWriteType(instr, method.Module, tables, VmOp.Box, 1, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Unbox_Any:
                return TryWriteType(instr, method.Module, tables, VmOp.UnboxAny, 1, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Castclass:
                return TryWriteType(instr, method.Module, tables, VmOp.Castclass, 1, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Isinst:
                return TryWriteType(instr, method.Module, tables, VmOp.Isinst, 1, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Newarr:
                return TryWriteType(instr, method.Module, tables, VmOp.Newarr, 1, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Ldelem_I4:
                return WriteSimple(buffer, VmOp.LdelemI4, 2, 1, out pop, out push, out op);
            case Code.Ldelem_I8:
                return WriteSimple(buffer, VmOp.LdelemI8, 2, 1, out pop, out push, out op);
            case Code.Ldelem_I:
                return WriteSimple(buffer, VmOp.LdelemI, 2, 1, out pop, out push, out op);
            case Code.Ldelem_R4:
                return WriteSimple(buffer, VmOp.LdelemR4, 2, 1, out pop, out push, out op);
            case Code.Ldelem_R8:
                return WriteSimple(buffer, VmOp.LdelemR8, 2, 1, out pop, out push, out op);
            case Code.Ldelem_Ref:
                return WriteSimple(buffer, VmOp.LdelemRef, 2, 1, out pop, out push, out op);
            case Code.Stelem_I4:
                return WriteSimple(buffer, VmOp.StelemI4, 3, 0, out pop, out push, out op);
            case Code.Stelem_I8:
                return WriteSimple(buffer, VmOp.StelemI8, 3, 0, out pop, out push, out op);
            case Code.Stelem_I:
                return WriteSimple(buffer, VmOp.StelemI, 3, 0, out pop, out push, out op);
            case Code.Stelem_R4:
                return WriteSimple(buffer, VmOp.StelemR4, 3, 0, out pop, out push, out op);
            case Code.Stelem_R8:
                return WriteSimple(buffer, VmOp.StelemR8, 3, 0, out pop, out push, out op);
            case Code.Stelem_Ref:
                return WriteSimple(buffer, VmOp.StelemRef, 3, 0, out pop, out push, out op);
            case Code.Ldind_I1:
                return WriteSimple(buffer, VmOp.LdindI1, 1, 1, out pop, out push, out op);
            case Code.Ldind_U1:
                return WriteSimple(buffer, VmOp.LdindU1, 1, 1, out pop, out push, out op);
            case Code.Ldind_I2:
                return WriteSimple(buffer, VmOp.LdindI2, 1, 1, out pop, out push, out op);
            case Code.Ldind_U2:
                return WriteSimple(buffer, VmOp.LdindU2, 1, 1, out pop, out push, out op);
            case Code.Ldind_I4:
                return WriteSimple(buffer, VmOp.LdindI4, 1, 1, out pop, out push, out op);
            case Code.Ldind_U4:
                return WriteSimple(buffer, VmOp.LdindU4, 1, 1, out pop, out push, out op);
            case Code.Ldind_I8:
                return WriteSimple(buffer, VmOp.LdindI8, 1, 1, out pop, out push, out op);
            case Code.Ldind_I:
                return WriteSimple(buffer, VmOp.LdindI, 1, 1, out pop, out push, out op);
            case Code.Ldind_R4:
                return WriteSimple(buffer, VmOp.LdindR4, 1, 1, out pop, out push, out op);
            case Code.Ldind_R8:
                return WriteSimple(buffer, VmOp.LdindR8, 1, 1, out pop, out push, out op);
            case Code.Ldind_Ref:
                return WriteSimple(buffer, VmOp.LdindRef, 1, 1, out pop, out push, out op);
            case Code.Stind_I1:
                return WriteSimple(buffer, VmOp.StindI1, 2, 0, out pop, out push, out op);
            case Code.Stind_I2:
                return WriteSimple(buffer, VmOp.StindI2, 2, 0, out pop, out push, out op);
            case Code.Stind_I4:
                return WriteSimple(buffer, VmOp.StindI4, 2, 0, out pop, out push, out op);
            case Code.Stind_I8:
                return WriteSimple(buffer, VmOp.StindI8, 2, 0, out pop, out push, out op);
            case Code.Stind_I:
                return WriteSimple(buffer, VmOp.StindI, 2, 0, out pop, out push, out op);
            case Code.Stind_R4:
                return WriteSimple(buffer, VmOp.StindR4, 2, 0, out pop, out push, out op);
            case Code.Stind_R8:
                return WriteSimple(buffer, VmOp.StindR8, 2, 0, out pop, out push, out op);
            case Code.Stind_Ref:
                return WriteSimple(buffer, VmOp.StindRef, 2, 0, out pop, out push, out op);
            case Code.Initobj:
                return TryWriteType(instr, method.Module, tables, VmOp.Initobj, 1, 0, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Ldobj:
                if (instr.Operand is TypeSpec ldobjTs && IsDirectOpenGenericVar(ldobjTs.TypeSig))
                    return WriteSimple(buffer, VmOp.LdindRef, 1, 1, out pop, out push, out op);
                return TryWriteType(instr, method.Module, tables, VmOp.Ldobj, 1, 1, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            case Code.Stobj:
                if (instr.Operand is TypeSpec stobjTs && IsDirectOpenGenericVar(stobjTs.TypeSig))
                    return WriteSimple(buffer, VmOp.StindRef, 2, 0, out pop, out push, out op);
                return TryWriteType(instr, method.Module, tables, VmOp.Stobj, 2, 0, staticDispatchOnly, buffer, out pop, out push, out skipReason, out op);
            default:
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        }
    }

    private static bool TryWriteConstrainedCallvirt(
        IList<Instruction> instructions,
        int idx,
        HashSet<Instruction> protectedTargets,
        MethodDef caller,
        VmMemberTables tables,
        List<byte> buffer,
        bool staticDispatchOnly,
        out int pop,
        out int push,
        out string? skipReason)
    {
        pop = 0;
        push = 0;
        skipReason = null;

        if (idx + 1 >= instructions.Count)
            return Fail(VmSkipReasons.InvalidBytecode, out skipReason);

        var next = instructions[idx + 1];
        if (next.OpCode.Code != Code.Callvirt || protectedTargets.Contains(next))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);

        if (instructions[idx].Operand is not ITypeDefOrRef constrainedType)
            return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
        if (VmStaticDispatchRules.HasOpenGenericParameter(constrainedType))
            return Fail(VmSkipReasons.Generic, out skipReason);
        if (constrainedType is TypeSpec { TypeSig: { } specSig } && IsForbiddenByRef(specSig, allowByRef: false))
            return Fail(VmSkipReasons.ByRef, out skipReason);
        if (IsByRefLike(constrainedType, assumeUnresolvedValueTypeIsByRefLike: false))
            return Fail(VmSkipReasons.ByRef, out skipReason);

        if (next.Operand is not IMethod called || VmStaticDispatchRules.HasOpenGenericMember(called))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (called.MethodSig is not { HasThis: true })
            return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
        if (!IsSupportedSignature(called, out var signatureReason))
            return Fail(signatureReason!, out skipReason);

        var argc = ParameterCount(called);
        if (argc > 255)
            return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);

        // Redirect constrained. Nullable<T> + callvirt object::{ToString,GetHashCode,Equals} to the
        // Nullable<T> override via direct Call so HasValue == false produces "" / 0 / (arg == null)
        // instead of null-dereferencing a boxed null Nullable<T>.
        if (VmStaticDispatchRules.IsNullableTypeDefOrRef(constrainedType) &&
            called.DeclaringType is not null &&
            string.Equals(called.DeclaringType.FullName, "System.Object", StringComparison.Ordinal) &&
            called.Name.String is "ToString" or "GetHashCode" or "Equals" &&
            caller.Module is { } nullableMod)
        {
            var nullableOverride = new MemberRefUser(nullableMod, called.Name, called.MethodSig, constrainedType);
            if (staticDispatchOnly && !VmStaticDispatchRules.CanStaticDispatchMethod(nullableOverride, isNewobj: false, nullableMod))
                return Fail(VmSkipReasons.InaccessibleMember, out skipReason);

            pop = argc;
            push = ReturnsVoid(called) ? 0 : 1;
            buffer.Add((byte)VmOp.Call);
            WriteU16(buffer, tables.AddMethod(nullableOverride, VmMemberTables.CallFlag));
            return true;
        }

        if (staticDispatchOnly && caller.Module is { } dest &&
            (!VmStaticDispatchRules.CanStaticDispatchType(constrainedType, VmOp.Box, dest) ||
             !VmStaticDispatchRules.CanStaticDispatchMethod(called, isNewobj: false, dest)))
        {
            return Fail(VmSkipReasons.InaccessibleMember, out skipReason);
        }

        pop = argc;
        push = ReturnsVoid(called) ? 0 : 1;
        buffer.Add((byte)VmOp.CallvirtConstrained);
        WriteU16(buffer, tables.AddMethod(called, VmMemberTables.CallvirtFlag));
        WriteU16(buffer, tables.AddType(constrainedType));
        return true;
    }

    private static bool TryWriteCall(
        Instruction instr,
        MethodDef caller,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        bool isCallvirt,
        bool staticDispatchOnly,
        List<byte> buffer,
        out int pop,
        out int push,
        out string? skipReason,
        out VmOp op)
    {
        pop = 0;
        push = 0;
        skipReason = null;
        op = default;

        if (instr.Operand is not IMethod called || VmStaticDispatchRules.HasOpenGenericMember(called))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (called.MethodSig is null)
            return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
        if (IsByRefLike(called.DeclaringType, assumeUnresolvedValueTypeIsByRefLike: false))
            return Fail(VmSkipReasons.ByRef, out skipReason);
        if (!isCallvirt && IsVirtualInstance(called))
            return Fail(VmSkipReasons.VirtualBaseCall, out skipReason);
        if (!IsSupportedSignature(called, out var signatureReason))
            return Fail(signatureReason!, out skipReason);

        var argc = ParameterCount(called);
        if (argc > 255)
            return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);

        pop = argc;
        push = ReturnsVoid(called) ? 0 : 1;

        if (!isCallvirt && called is MethodDef def && virtualizedIds.TryGetValue(def, out var id)
            && !def.IsConstructor
            && !def.HasGenericParameters
            && !HasGenericDeclaringType(def.DeclaringType)
            && !NeedsPreciseTypeInit(def, caller))
        {
            if (id is < 0 or > ushort.MaxValue)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);

            op = VmOp.CallVm;
            buffer.Add((byte)VmOp.CallVm);
            WriteU16(buffer, (ushort)id);
            buffer.Add((byte)argc);
            return true;
        }

        if (staticDispatchOnly && caller.Module is { } dest &&
            !VmStaticDispatchRules.CanStaticDispatchMethod(called, isNewobj: false, dest))
        {
            return Fail(VmSkipReasons.InaccessibleMember, out skipReason);
        }

        op = isCallvirt ? VmOp.Callvirt : VmOp.Call;
        buffer.Add((byte)op);
        var callFlag = isCallvirt ? VmMemberTables.CallvirtFlag : VmMemberTables.CallFlag;
        WriteU16(buffer, tables.AddMethod(called, callFlag));
        return true;
    }

    private static bool TryWriteNewobj(
        Instruction instr,
        ModuleDef? callerModule,
        VmMemberTables tables,
        bool staticDispatchOnly,
        List<byte> buffer,
        out int pop,
        out int push,
        out string? skipReason,
        out VmOp op)
    {
        pop = 0;
        push = 0;
        skipReason = null;
        op = default;

        if (instr.Operand is not IMethod ctor || VmStaticDispatchRules.HasOpenGenericMember(ctor))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (ctor.MethodSig is null)
            return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
        if (IsByRefLike(ctor.DeclaringType, assumeUnresolvedValueTypeIsByRefLike: false))
            return Fail(VmSkipReasons.ByRef, out skipReason);
        if (!IsSupportedSignature(ctor, out var ctorReason))
            return Fail(ctorReason!, out skipReason);
        if (staticDispatchOnly && callerModule is { } dest &&
            !VmStaticDispatchRules.CanStaticDispatchMethod(ctor, isNewobj: true, dest))
        {
            return Fail(VmSkipReasons.InaccessibleMember, out skipReason);
        }

        pop = ctor.MethodSig.Params.Count;
        push = 1;
        op = VmOp.Newobj;
        buffer.Add((byte)VmOp.Newobj);
        WriteU16(buffer, tables.AddMethod(ctor, VmMemberTables.NewobjFlag));
        return true;
    }

    private static bool TryWriteField(
        Instruction instr,
        ModuleDef? callerModule,
        VmMemberTables tables,
        VmOp opcode,
        int popCount,
        int pushCount,
        bool staticDispatchOnly,
        List<byte> buffer,
        out int pop,
        out int push,
        out string? skipReason,
        out VmOp op)
    {
        pop = popCount;
        push = pushCount;
        skipReason = null;
        op = opcode;
        if (instr.Operand is not IField field || VmStaticDispatchRules.HasOpenGenericMember(field))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (IsByRefLike(field.DeclaringType, assumeUnresolvedValueTypeIsByRefLike: false))
            return Fail(VmSkipReasons.ByRef, out skipReason);
        var resolvedFieldType = VmStaticDispatchRules.ResolveMemberTypeSig(field.FieldSig?.Type, field.DeclaringType);
        if (resolvedFieldType is null)
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (!IsSupportedType(resolvedFieldType, out var fieldReason, allowByRef: false))
            return Fail(fieldReason!, out skipReason);
        var isWrite = opcode is VmOp.Stfld or VmOp.Stsfld;
        if (staticDispatchOnly && callerModule is { } dest &&
            !VmStaticDispatchRules.CanStaticDispatchField(field, isWrite, dest))
        {
            return Fail(VmSkipReasons.InaccessibleMember, out skipReason);
        }

        buffer.Add((byte)opcode);
        WriteU16(buffer, tables.AddField(field, opcode is VmOp.Ldsfld or VmOp.Stsfld));
        return true;
    }

    private static bool TryWriteType(
        Instruction instr,
        ModuleDef? callerModule,
        VmMemberTables tables,
        VmOp opcode,
        int popCount,
        int pushCount,
        bool staticDispatchOnly,
        List<byte> buffer,
        out int pop,
        out int push,
        out string? skipReason,
        out VmOp op)
    {
        pop = popCount;
        push = pushCount;
        skipReason = null;
        op = opcode;
        if (instr.Operand is not ITypeDefOrRef type)
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (VmStaticDispatchRules.HasOpenGenericParameter(type))
            return Fail(VmSkipReasons.Generic, out skipReason);
        if (type is TypeSpec { TypeSig: { } specSig } && IsForbiddenByRef(specSig, allowByRef: false))
            return Fail(VmSkipReasons.ByRef, out skipReason);
        if (opcode is not VmOp.Newarr && IsByRefLike(type, assumeUnresolvedValueTypeIsByRefLike: false))
            return Fail(VmSkipReasons.ByRef, out skipReason);
        if (staticDispatchOnly && callerModule is { } dest &&
            !VmStaticDispatchRules.CanStaticDispatchType(type, opcode, dest))
        {
            return Fail(VmSkipReasons.InaccessibleMember, out skipReason);
        }

        buffer.Add((byte)opcode);
        WriteU16(buffer, tables.AddType(type));
        return true;
    }

    private static bool WriteSimple(
        List<byte> buffer,
        VmOp opcode,
        int popCount,
        int pushCount,
        out int pop,
        out int push,
        out VmOp op,
        Action<List<byte>>? extra = null)
    {
        buffer.Add((byte)opcode);
        extra?.Invoke(buffer);
        pop = popCount;
        push = pushCount;
        op = opcode;
        return true;
    }

    private static Action<List<byte>> WriteI32Action(int value) => buffer => WriteI32(buffer, value);

    private static bool WriteIndex(
        List<byte> buffer,
        VmOp opcode,
        int index,
        int popCount,
        int pushCount,
        out int pop,
        out int push,
        out VmOp op)
    {
        buffer.Add((byte)opcode);
        buffer.Add((byte)index);
        pop = popCount;
        push = pushCount;
        op = opcode;
        return true;
    }

    private static bool Fail(string reason, out string? skipReason)
    {
        skipReason = reason;
        return false;
    }

    private static bool TryBinary(Code code, out VmOp op)
    {
        op = code switch
        {
            Code.Add => VmOp.Add,
            Code.Sub => VmOp.Sub,
            Code.Mul => VmOp.Mul,
            Code.Div => VmOp.Div,
            Code.Rem => VmOp.Rem,
            Code.Div_Un => VmOp.DivUn,
            Code.Rem_Un => VmOp.RemUn,
            Code.And => VmOp.And,
            Code.Or => VmOp.Or,
            Code.Xor => VmOp.Xor,
            Code.Shl => VmOp.Shl,
            Code.Shr => VmOp.Shr,
            Code.Shr_Un => VmOp.ShrUn,
            Code.Ceq => VmOp.Ceq,
            Code.Cgt => VmOp.Cgt,
            Code.Cgt_Un => VmOp.CgtUn,
            Code.Clt => VmOp.Clt,
            Code.Clt_Un => VmOp.CltUn,
            _ => default
        };
        return op != default;
    }

    private static bool TryUnary(Code code, out VmOp op)
    {
        op = code switch
        {
            Code.Not => VmOp.Not,
            Code.Neg => VmOp.Neg,
            Code.Conv_I4 => VmOp.ConvI4,
            Code.Conv_I8 => VmOp.ConvI8,
            Code.Conv_R4 => VmOp.ConvR4,
            Code.Conv_R8 => VmOp.ConvR8,
            Code.Conv_U4 => VmOp.ConvU4,
            Code.Conv_U8 => VmOp.ConvU8,
            Code.Conv_I => VmOp.ConvI,
            Code.Conv_U => VmOp.ConvU,
            _ => default
        };
        return op != default;
    }

    private static bool TryBranch(Code code, out VmOp op, out int pops, out bool terminal)
    {
        terminal = false;
        pops = 0;
        switch (code)
        {
            case Code.Br or Code.Br_S:
                op = VmOp.Br;
                terminal = true;
                return true;
            case Code.Brtrue or Code.Brtrue_S:
                op = VmOp.Brtrue;
                pops = 1;
                return true;
            case Code.Brfalse or Code.Brfalse_S:
                op = VmOp.Brfalse;
                pops = 1;
                return true;
            case Code.Beq or Code.Beq_S:
                op = VmOp.Beq;
                pops = 2;
                return true;
            case Code.Bne_Un or Code.Bne_Un_S:
                op = VmOp.Bne;
                pops = 2;
                return true;
            case Code.Blt or Code.Blt_S:
                op = VmOp.Blt;
                pops = 2;
                return true;
            case Code.Ble or Code.Ble_S:
                op = VmOp.Ble;
                pops = 2;
                return true;
            case Code.Bgt or Code.Bgt_S:
                op = VmOp.Bgt;
                pops = 2;
                return true;
            case Code.Bge or Code.Bge_S:
                op = VmOp.Bge;
                pops = 2;
                return true;
            case Code.Blt_Un or Code.Blt_Un_S:
                op = VmOp.BltUn;
                pops = 2;
                return true;
            case Code.Ble_Un or Code.Ble_Un_S:
                op = VmOp.BleUn;
                pops = 2;
                return true;
            case Code.Bgt_Un or Code.Bgt_Un_S:
                op = VmOp.BgtUn;
                pops = 2;
                return true;
            case Code.Bge_Un or Code.Bge_Un_S:
                op = VmOp.BgeUn;
                pops = 2;
                return true;
            default:
                op = default;
                return false;
        }
    }

    private static bool TryReadLdcI4(Instruction instr, out int value)
    {
        value = 0;
        if (instr.OpCode == OpCodes.Ldc_I4_M1)
        {
            value = -1;
            return true;
        }

        if (instr.OpCode.Code is >= Code.Ldc_I4_0 and <= Code.Ldc_I4_8)
        {
            value = instr.OpCode.Code - Code.Ldc_I4_0;
            return true;
        }

        if (instr.OpCode == OpCodes.Ldc_I4_S && instr.Operand is sbyte sb)
        {
            value = sb;
            return true;
        }

        if (instr.OpCode == OpCodes.Ldc_I4)
        {
            switch (instr.Operand)
            {
                case int i:
                    value = i;
                    return true;
                case uint u:
                    value = unchecked((int)u);
                    return true;
                case sbyte s:
                    value = s;
                    return true;
                case byte b:
                    value = b;
                    return true;
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool TryReadI8(Instruction instr, out long value)
    {
        switch (instr.Operand)
        {
            case long l:
                value = l;
                return true;
            case ulong ul:
                value = unchecked((long)ul);
                return true;
            case int i:
                value = i;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryReadR4(Instruction instr, out float value)
    {
        switch (instr.Operand)
        {
            case float f:
                value = f;
                return true;
            case int bits:
                value = BitConverter.Int32BitsToSingle(bits);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryReadR8(Instruction instr, out double value)
    {
        switch (instr.Operand)
        {
            case double d:
                value = d;
                return true;
            case float f:
                value = f;
                return true;
            case long bits:
                value = BitConverter.Int64BitsToDouble(bits);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryReadLdarg(Instruction instr, out int index)
    {
        index = 0;
        if (instr.OpCode.Code is >= Code.Ldarg_0 and <= Code.Ldarg_3)
        {
            index = instr.OpCode.Code - Code.Ldarg_0;
            return true;
        }

        if (instr.OpCode is OpCode { Code: Code.Ldarg or Code.Ldarg_S })
            return TryReadIndexOperand(instr.Operand, out index);
        return false;
    }

    private static bool TryReadStarg(Instruction instr, out int index)
    {
        index = 0;
        if (instr.OpCode is OpCode { Code: Code.Starg or Code.Starg_S })
            return TryReadIndexOperand(instr.Operand, out index);
        return false;
    }

    private static bool TryReadLdloc(Instruction instr, out int index)
    {
        index = 0;
        if (instr.OpCode.Code is >= Code.Ldloc_0 and <= Code.Ldloc_3)
        {
            index = instr.OpCode.Code - Code.Ldloc_0;
            return true;
        }

        if (instr.OpCode is OpCode { Code: Code.Ldloc or Code.Ldloc_S } && instr.Operand is Local local)
        {
            index = local.Index;
            return true;
        }

        if (instr.OpCode is OpCode { Code: Code.Ldloc or Code.Ldloc_S })
            return TryReadIndexOperand(instr.Operand, out index);
        return false;
    }

    private static bool TryReadStloc(Instruction instr, out int index)
    {
        index = 0;
        if (instr.OpCode.Code is >= Code.Stloc_0 and <= Code.Stloc_3)
        {
            index = instr.OpCode.Code - Code.Stloc_0;
            return true;
        }

        if (instr.OpCode is OpCode { Code: Code.Stloc or Code.Stloc_S } && instr.Operand is Local local)
        {
            index = local.Index;
            return true;
        }

        if (instr.OpCode is OpCode { Code: Code.Stloc or Code.Stloc_S })
            return TryReadIndexOperand(instr.Operand, out index);
        return false;
    }

    private static bool TryReadLdloca(Instruction instr, out int index)
    {
        index = 0;
        if (instr.OpCode is OpCode { Code: Code.Ldloca or Code.Ldloca_S })
            return TryReadIndexOperand(instr.Operand, out index);
        return false;
    }

    private static bool TryReadLdarga(Instruction instr, out int index)
    {
        index = 0;
        if (instr.OpCode is OpCode { Code: Code.Ldarga or Code.Ldarga_S })
            return TryReadIndexOperand(instr.Operand, out index);
        return false;
    }

    private static bool TryReadIndexOperand(object? operand, out int index)
    {
        switch (operand)
        {
            case Parameter p:
                index = p.Index;
                return true;
            case Local local:
                index = local.Index;
                return true;
            case byte b:
                index = b;
                return true;
            case ushort us:
                index = us;
                return true;
            case int i:
                index = i;
                return true;
            default:
                index = 0;
                return false;
        }
    }

    private static bool IsSupportedSignature(IMethod method, out string? reason)
    {
        reason = null;
        var sig = method.MethodSig;
        if (sig is null)
            return true;
        if ((sig.CallingConvention & CallingConvention.Mask) == CallingConvention.VarArg
            || (sig.ParamsAfterSentinel is not null && sig.ParamsAfterSentinel.Count > 0))
        {
            reason = VmSkipReasons.UnsupportedOpcode;
            return false;
        }
        var resolvedRet = VmStaticDispatchRules.ResolveMemberTypeSig(sig.RetType, method);
        if (resolvedRet is null)
        {
            reason = VmSkipReasons.UnsupportedOpcode;
            return false;
        }
        if (!IsSupportedType(resolvedRet, out reason, allowByRef: false))
            return false;
        foreach (var param in sig.Params)
        {
            var resolvedParam = VmStaticDispatchRules.ResolveMemberTypeSig(param, method);
            if (resolvedParam is null)
            {
                reason = VmSkipReasons.UnsupportedOpcode;
                return false;
            }
            if (!IsSupportedType(resolvedParam, out reason, allowByRef: true))
                return false;
        }

        return true;
    }

    private static bool IsSupportedType(TypeSig? sig, out string? reason, bool allowByRef = false)
    {
        reason = null;
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
            return true;
        if (sig is ByRefSig byRef)
        {
            if (!allowByRef)
            {
                reason = VmSkipReasons.ByRef;
                return false;
            }
            var inner = byRef.Next?.RemovePinnedAndModifiers();
            if (inner is null || inner.ElementType == ElementType.Void || inner.ElementType == ElementType.ByRef)
            {
                reason = VmSkipReasons.ByRef;
                return false;
            }
            return IsSupportedType(inner, out reason, allowByRef: false);
        }

        if (sig.ElementType is ElementType.Ptr or ElementType.FnPtr or ElementType.TypedByRef
            || IsByRefLike(sig, assumeUnresolvedValueTypeIsByRefLike: false))
        {
            reason = VmSkipReasons.ByRef;
            return false;
        }

        return true;
    }

    private static bool IsNullableSig(TypeSig? sig) =>
        sig?.RemovePinnedAndModifiers() is GenericInstSig generic
        && generic.GenericType?.TypeDefOrRef?.FullName == NullableFullName;

    private static bool IsUnsupportedValueType(TypeSig? sig)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is ByRefSig byRef)
            sig = byRef.Next?.RemovePinnedAndModifiers();
        if (sig is null)
            return false;
        return false;
    }

    /// <summary>
    /// A static callee on another type with a precise-init (not beforefieldinit) static constructor
    /// must be entered through its stub: CallVm skips the stub, so the type would never initialize.
    /// Within one type the caller's own stub has already run the initializer.
    /// </summary>
    private static bool NeedsPreciseTypeInit(MethodDef callee, MethodDef caller)
    {
        if (!callee.IsStatic || callee.DeclaringType is not { } type)
            return false;
        if (ReferenceEquals(type, caller.DeclaringType))
            return false;
        return !type.IsBeforeFieldInit && type.FindStaticConstructor() is not null;
    }

    private static bool TryWriteLocalInit(
        CilBody body,
        ModuleDef? methodModule,
        VmMemberTables tables,
        List<byte> buffer,
        out int maxLocalIndex,
        out string? skipReason)
    {
        maxLocalIndex = -1;
        skipReason = null;
        foreach (var local in body.Variables)
        {
            var sig = local.Type.RemovePinnedAndModifiers();
            switch (sig?.ElementType)
            {
                case ElementType.Boolean or ElementType.Char
                    or ElementType.I1 or ElementType.U1
                    or ElementType.I2 or ElementType.U2
                    or ElementType.I4 or ElementType.U4:
                    continue; // a fresh frame slot already reads as int32 zero
                case ElementType.I8 or ElementType.U8 or ElementType.I or ElementType.U:
                    buffer.Add((byte)VmOp.LdcI8);
                    WriteI64(buffer, 0);
                    break;
                case ElementType.R4:
                    buffer.Add((byte)VmOp.LdcR4);
                    WriteI32(buffer, 0);
                    break;
                case ElementType.R8:
                    buffer.Add((byte)VmOp.LdcR8);
                    WriteI64(buffer, 0);
                    break;
                case ElementType.Class or ElementType.Object or ElementType.String
                    or ElementType.SZArray or ElementType.Array or ElementType.ByRef
                    or ElementType.Var or ElementType.MVar:
                    buffer.Add((byte)VmOp.Ldnull);
                    break;
                case ElementType.GenericInst:
                    if (!sig.IsValueType || IsNullableSig(sig))
                    {
                        buffer.Add((byte)VmOp.Ldnull);
                        break;
                    }

                    buffer.Add((byte)VmOp.Ldloca);
                    buffer.Add((byte)local.Index);
                    buffer.Add((byte)VmOp.Initobj);
                    WriteU16(buffer, tables.AddType(sig.ToTypeDefOrRef()));
                    if (local.Index > maxLocalIndex)
                        maxLocalIndex = local.Index;
                    continue;
                case ElementType.ValueType:
                    if (sig is TypeDefOrRefSig vtTdr &&
                        vtTdr.TypeDefOrRef?.FullName is "System.IntPtr" or "System.UIntPtr")
                    {
                        buffer.Add((byte)VmOp.LdcI8);
                        WriteI64(buffer, 0);
                        break;
                    }

                    if (TryGetEnumUnderlyingElementType(sig, methodModule, out var enumUnderlying))
                    {
                        if (enumUnderlying is ElementType.I8 or ElementType.U8)
                        {
                            buffer.Add((byte)VmOp.LdcI8);
                            WriteI64(buffer, 0);
                            break;
                        }
                        continue;
                    }

                    buffer.Add((byte)VmOp.Ldloca);
                    buffer.Add((byte)local.Index);
                    buffer.Add((byte)VmOp.Initobj);
                    WriteU16(buffer, tables.AddType(sig.ToTypeDefOrRef()));
                    if (local.Index > maxLocalIndex)
                        maxLocalIndex = local.Index;
                    continue;
                default:
                    skipReason = VmSkipReasons.NonPrimitiveValuetype;
                    return false;
            }

            buffer.Add((byte)VmOp.Stloc);
            buffer.Add((byte)local.Index);
            if (local.Index > maxLocalIndex)
                maxLocalIndex = local.Index;
        }

        return true;
    }

    private static bool TryGetEnumUnderlyingElementType(TypeSig sig, ModuleDef? methodModule, out ElementType elementType)
    {
        elementType = ElementType.End;
        if (methodModule is not null &&
            VmStaticDispatchRules.TryClassifyTypeSig(sig, methodModule, out _, out _, out var underlying) &&
            underlying is { } eu)
        {
            elementType = eu;
            return true;
        }

        if (sig is TypeDefOrRefSig tdr &&
            tdr.TypeDefOrRef?.ResolveTypeDef() is { IsEnum: true } enumDef &&
            enumDef.GetEnumUnderlyingType()?.RemovePinnedAndModifiers() is { } raw)
        {
            elementType = raw.ElementType;
            return true;
        }

        return false;
    }

    private static bool IsForbiddenByRef(TypeSig? sig, bool allowByRef = false)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
            return false;
        if (sig is ByRefSig byRef)
        {
            if (!allowByRef)
                return true;
            var inner = byRef.Next?.RemovePinnedAndModifiers();
            if (inner is null || inner.ElementType == ElementType.Void)
                return true;
            return IsForbiddenByRef(inner, allowByRef: false);
        }
        if (sig.ElementType is ElementType.Ptr or ElementType.FnPtr or ElementType.TypedByRef)
            return true;
        return IsByRefLike(sig);
    }

    private static bool IsByRefLike(TypeSig sig, bool assumeUnresolvedValueTypeIsByRefLike = true)
    {
        sig = sig.RemovePinnedAndModifiers();
        if (sig is null)
            return false;

        if (sig is GenericInstSig generic)
        {
            var inner = generic.GenericType;
            if (inner is null)
                return false;

            var resolved = inner.TypeDefOrRef?.ResolveTypeDef();
            if (resolved is not null)
                return HasIsByRefLikeAttribute(resolved);

            if (inner.TypeDefOrRef is TypeSpec spec)
            {
                var specSig = spec.TypeSig?.RemovePinnedAndModifiers();
                if (specSig is not null && IsByRefLike(specSig, assumeUnresolvedValueTypeIsByRefLike))
                    return true;
            }

            if (!sig.IsValueType)
                return false;

            // Only fall back to known BCL names when the type is an unresolved value type.
            return IsByRefLikeName(sig.TypeName)
                || IsByRefLikeFullName(sig.FullName)
                || IsByRefLikeName(inner.TypeName)
                || IsByRefLikeFullName(inner.FullName)
                || IsByRefLike(inner.TypeDefOrRef, assumeUnresolvedValueTypeIsByRefLike: false, isValueType: true);
        }

        if (sig is TypeDefOrRefSig tdr)
        {
            return IsByRefLike(
                tdr.TypeDefOrRef,
                assumeUnresolvedValueTypeIsByRefLike,
                isValueType: tdr.ElementType is ElementType.ValueType);
        }

        return false;
    }

    private static bool IsByRefLike(
        ITypeDefOrRef? typeRef,
        bool assumeUnresolvedValueTypeIsByRefLike = true,
        bool? isValueType = null)
    {
        if (typeRef is null)
            return false;

        if (typeRef is TypeSpec spec)
        {
            var inner = spec.TypeSig?.RemovePinnedAndModifiers();
            return inner is not null && IsByRefLike(inner, assumeUnresolvedValueTypeIsByRefLike);
        }

        var type = typeRef.ResolveTypeDef();
        if (type is not null)
            return HasIsByRefLikeAttribute(type);

        if (isValueType == false)
            return false;

        if (IsByRefLikeName(UTF8String.ToSystemStringOrEmpty(typeRef.Name)) ||
            IsByRefLikeFullName(typeRef.FullName))
            return true;

        if (isValueType != true)
            return false;

        if (VmStaticDispatchRules.IsKnownFrameworkNonRefStruct(typeRef))
            return false;

        return assumeUnresolvedValueTypeIsByRefLike;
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

    private static bool IsByRefLikeName(string? name) =>
        name is "Span`1"
            or "ReadOnlySpan`1"
            or "TypedReference"
            or "ArgIterator"
            or "RuntimeArgumentHandle"
            or "Utf8JsonReader"
            or "SequenceReader`1"
            or "DefaultInterpolatedStringHandler"
            or "SpanSplitEnumerator`1";

    private static readonly string[] KnownByRefLikeFullNames =
    [
        "System.Span`1",
        "System.ReadOnlySpan`1",
        "System.TypedReference",
        "System.ArgIterator",
        "System.RuntimeArgumentHandle",
        "System.Text.Json.Utf8JsonReader",
        "System.Buffers.SequenceReader`1",
        "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler",
        "System.MemoryExtensions/SpanSplitEnumerator`1",
        "System.MemoryExtensions+SpanSplitEnumerator`1"
    ];

    private static bool IsByRefLikeFullName(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return false;

        foreach (var prefix in KnownByRefLikeFullNames)
        {
            if (fullName.Length == prefix.Length)
            {
                if (string.Equals(fullName, prefix, StringComparison.Ordinal))
                    return true;
            }
            else if (fullName.Length > prefix.Length &&
                     fullName.StartsWith(prefix, StringComparison.Ordinal) &&
                     fullName[prefix.Length] is '<' or '[' or '/' or '+')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVirtualInstance(IMethod called)
    {
        if (called.MethodSig is { HasThis: false })
            return false;
        if (called.Name == ".ctor" || IsValueTypeDeclaringType(called.DeclaringType))
            return false;
        if (called.DeclaringType?.FullName == "System.Object" && called.Name == "GetType")
            return false;
        var baseMethod = called is MethodSpec ms ? ms.Method : called;
        var resolved = baseMethod?.ResolveMethodDef();
        // An unresolved instance call (base.F() whose declaring type is not in this module)
        // must not be encoded as a plain call. The VM would dispatch it virtually and can recurse.
        if (resolved is null)
            return true;
        return resolved.IsVirtual && !resolved.IsFinal && !resolved.IsStatic;
    }

    private static bool IsValueTypeDeclaringType(ITypeDefOrRef? type)
    {
        if (type is null)
            return false;
        if (type is TypeSpec spec)
        {
            var sig = spec.TypeSig?.RemovePinnedAndModifiers();
            if (sig is GenericInstSig gi)
                return gi.GenericType?.IsValueType == true || VmStaticDispatchRules.IsKnownFrameworkNonRefStruct(gi.GenericType?.TypeDefOrRef);
            return sig is ValueTypeSig || IsValueTypeDeclaringType(sig?.ToTypeDefOrRef());
        }

        if (type.IsValueType)
            return true;
        if (VmStaticDispatchRules.IsKnownFrameworkNonRefStruct(type) ||
            VmStaticDispatchRules.IsNullableTypeDefOrRef(type))
            return true;
        return type.FullName is "System.Boolean" or "System.Char" or "System.SByte" or "System.Byte"
            or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
            or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double"
            or "System.IntPtr" or "System.UIntPtr";
    }

    private static int ParameterCount(IMethod method)
    {
        if (method is MethodDef def)
            return def.Parameters.Count;
        var sig = method.MethodSig
            ?? throw new InvalidOperationException("Method signature is required.");
        var count = sig.Params.Count;
        if (sig.HasThis && !sig.ExplicitThis)
            count++;
        return count;
    }

    private static bool ReturnsVoid(IMethod method) =>
        method.MethodSig?.RetType.RemovePinnedAndModifiers()?.ElementType == ElementType.Void;

    private static void WriteU16(List<byte> buffer, ushort value)
    {
        Span<byte> tmp = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(tmp, value);
        buffer.Add(tmp[0]);
        buffer.Add(tmp[1]);
    }

    private static void WriteU16At(List<byte> buffer, int index, ushort value)
    {
        Span<byte> tmp = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(tmp, value);
        buffer[index] = tmp[0];
        buffer[index + 1] = tmp[1];
    }

    private static void WriteI32(List<byte> buffer, int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, value);
        buffer.Add(tmp[0]);
        buffer.Add(tmp[1]);
        buffer.Add(tmp[2]);
        buffer.Add(tmp[3]);
    }

    internal static byte[] ClassifyLocalKinds(MethodDef method)
    {
        var variables = method.Body?.Variables;
        if (variables is null || variables.Count == 0)
            return Array.Empty<byte>();

        var kinds = new byte[variables.Count];
        var module = method.Module;
        for (var i = 0; i < variables.Count; i++)
        {
            var sig = variables[i].Type.RemovePinnedAndModifiers() ?? variables[i].Type;
            kinds[i] = module is not null &&
                       VmStaticDispatchRules.TryClassifyTypeSig(sig, module, out var kind, out _, out _)
                ? kind
                : VmStaticDispatchRules.VmKindUnknown;
        }

        return kinds;
    }

    internal static (int[] LocalKindCounts, byte[] LocalKinds) PackLocalKinds(IReadOnlyList<EncodedMethod> encoded)
    {
        var counts = new int[encoded.Count];
        var total = 0;
        var perMethod = new byte[encoded.Count][];
        for (var i = 0; i < encoded.Count; i++)
        {
            var kinds = ClassifyLocalKinds(encoded[i].Method);
            perMethod[i] = kinds;
            counts[i] = kinds.Length;
            total += kinds.Length;
        }

        if (total == 0)
            return (counts, Array.Empty<byte>());

        var packed = new byte[total];
        var offset = 0;
        for (var i = 0; i < perMethod.Length; i++)
        {
            var kinds = perMethod[i];
            if (kinds.Length == 0)
                continue;
            Buffer.BlockCopy(kinds, 0, packed, offset, kinds.Length);
            offset += kinds.Length;
        }

        return (counts, packed);
    }

    internal static (int[] EhStarts, int[] EhTable) PackEhTables(IReadOnlyList<EncodedMethod> encoded)
    {
        var total = 0;
        for (var i = 0; i < encoded.Count; i++)
            total += encoded[i].EhClauses.Length;

        if (total == 0)
            return (Array.Empty<int>(), Array.Empty<int>());

        var ehStarts = new int[encoded.Count + 1];
        var ehTable = new int[checked(total * 3)];
        var cursor = 0;
        for (var i = 0; i < encoded.Count; i++)
        {
            ehStarts[i] = cursor;
            var clauses = encoded[i].EhClauses;
            for (var j = 0; j < clauses.Length; j++)
            {
                var c = clauses[j];
                ehTable[cursor * 3 + 0] = c.TryStart | (c.TryEnd << 16);
                ehTable[cursor * 3 + 1] = c.HandlerStart | (c.HandlerEnd << 16);
                ehTable[cursor * 3 + 2] = c.Kind | (c.CatchTypeIdx << 16);
                cursor++;
            }
        }

        ehStarts[encoded.Count] = cursor;
        return (ehStarts, ehTable);
    }

    private static void WriteI64(List<byte> buffer, long value)
    {
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(tmp, value);
        buffer.Add(tmp[0]);
        buffer.Add(tmp[1]);
        buffer.Add(tmp[2]);
        buffer.Add(tmp[3]);
        buffer.Add(tmp[4]);
        buffer.Add(tmp[5]);
        buffer.Add(tmp[6]);
        buffer.Add(tmp[7]);
    }
}
