using System.Buffers.Binary;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.Virtualization;

/// <summary>
/// A virtualized method's encoded bytecode and exact runtime frame dimensions.
/// </summary>
internal sealed record EncodedMethod(MethodDef Method, byte[] Code, int LocalCount, int MaxStack);

/// <summary>
/// Encodes eligible CIL into the Obfy VM ISA. Does not mutate method bodies.
/// </summary>
public static class VmEncoder
{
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
        bool staticDispatchOnly = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(virtualizedIds);
        ArgumentNullException.ThrowIfNull(tables);

        code = Array.Empty<byte>();
        localCount = 0;
        maxStack = 0;
        skipReason = null;

        if (method.Body is null || !method.HasBody || method.IsAbstract || method.IsPinvokeImpl
            || method.IsNative || method.IsRuntime)
        {
            skipReason = VmSkipReasons.NoBody;
            return false;
        }

        if (method.IsConstructor)
        {
            skipReason = VmSkipReasons.Constructor;
            return false;
        }

        if (method.HasGenericParameters || (method.DeclaringType?.HasGenericParameters ?? false))
        {
            skipReason = VmSkipReasons.Generic;
            return false;
        }

        var body = method.Body;
        if (body.HasExceptionHandlers)
        {
            skipReason = VmSkipReasons.ExceptionHandlers;
            return false;
        }

        if (body.MaxStack > VmIsa.MaxEvalStack)
        {
            skipReason = VmSkipReasons.StackTooDeep;
            return false;
        }

        if (IsForbiddenByRef(method.MethodSig?.RetType))
        {
            skipReason = VmSkipReasons.ByRef;
            return false;
        }

        if (IsNonPrimitiveValueType(method.MethodSig?.RetType))
        {
            skipReason = VmSkipReasons.NonPrimitiveValuetype;
            return false;
        }

        foreach (var param in method.Parameters)
        {
            if (IsForbiddenByRef(param.Type))
            {
                skipReason = VmSkipReasons.ByRef;
                return false;
            }

            if (IsNonPrimitiveValueType(param.Type))
            {
                skipReason = VmSkipReasons.NonPrimitiveValuetype;
                return false;
            }
        }

        foreach (var local in body.Variables)
        {
            if (IsForbiddenByRef(local.Type))
            {
                skipReason = VmSkipReasons.ByRef;
                return false;
            }

            if (IsNonPrimitiveValueType(local.Type))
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
                (!VmStaticDispatchRules.IsAccessibleTypeSig(retSig, destModule) ||
                 !VmStaticDispatchRules.TryClassifyTypeSig(retSig, destModule, out _, out _, out _)))
            {
                skipReason = VmSkipReasons.InaccessibleMember;
                return false;
            }

            foreach (var param in method.Parameters)
            {
                if (!param.IsHiddenThisParameter &&
                    (!VmStaticDispatchRules.IsAccessibleTypeSig(param.Type, destModule) ||
                     !VmStaticDispatchRules.TryClassifyTypeSig(param.Type, destModule, out _, out _, out _)))
                {
                    skipReason = VmSkipReasons.InaccessibleMember;
                    return false;
                }
            }

            foreach (var local in body.Variables)
            {
                if (!VmStaticDispatchRules.IsAccessibleTypeSig(local.Type, destModule) ||
                    !VmStaticDispatchRules.TryClassifyTypeSig(local.Type, destModule, out _, out _, out _))
                {
                    skipReason = VmSkipReasons.InaccessibleMember;
                    return false;
                }
            }
        }

        var checkpoint = tables.CaptureCheckpoint();
        var buffer = new List<byte>();
        var offsets = new Dictionary<Instruction, int>();
        var fixups = new List<(int OperandIndex, Instruction Target)>();
        var effects = new List<(int Pop, int Push, bool Terminal, Instruction? Target, IList<Instruction>? SwitchTargets)>(body.Instructions.Count);
        var instrIndices = new Dictionary<Instruction, int>(body.Instructions.Count);
        VmOp? lastOp = null;

        // A VM frame starts with every local as int32 zero. Locals of any other type get a typed
        // zero first, so a read before the first store (VB, F#, hand-written IL) sees the CLR value.
        if (!TryWriteLocalInit(body, buffer, out var maxLocalIndex, out var initReason))
        {
            skipReason = initReason;
            return false;
        }

        var peakStack = buffer.Count > 0 ? 1 : 0;

        for (var idx = 0; idx < body.Instructions.Count; idx++)
        {
            var instr = body.Instructions[idx];
            instrIndices[instr] = idx;
            offsets[instr] = buffer.Count;

            var codeName = instr.OpCode.Code;
            if (codeName is Code.Nop or Code.Unaligned)
            {
                effects.Add((0, 0, false, null, null));
                continue;
            }

            if (codeName is Code.Volatile)
            {
                skipReason = VmSkipReasons.UnsupportedOpcode;
                tables.Rollback(checkpoint);
                return false;
            }

            bool written;
            int pop, push;
            bool terminal;
            Instruction? target;
            IList<Instruction>? switchTargets;
            string? writeReason;
            VmOp op;
            try
            {
                written = TryWrite(
                    instr,
                    method,
                    virtualizedIds,
                    tables,
                    buffer,
                    staticDispatchOnly,
                    out pop,
                    out push,
                    out terminal,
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
            if (op is VmOp.Ldloc or VmOp.Stloc)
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

            effects.Add((pop, push, terminal, target, switchTargets));
        }

        // Fixed-point BFS over all reachable instructions so backward-branched loop bodies
        // (entered after an unconditional br to the loop tail check) are measured in peakStack.
        var heightAt = new Dictionary<int, int>(body.Instructions.Count);
        var queue = new Queue<int>();
        if (effects.Count > 0)
        {
            heightAt[0] = 0;
            queue.Enqueue(0);
        }

        while (queue.Count > 0)
        {
            var idx = queue.Dequeue();
            var current = heightAt[idx];
            var effect = effects[idx];
            var next = current - effect.Pop + effect.Push;
            if (current < effect.Pop || next < 0)
            {
                skipReason = VmSkipReasons.StackHeightMismatch;
                tables.Rollback(checkpoint);
                return false;
            }
            if (current > peakStack)
                peakStack = current;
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

            if (!effect.Terminal && idx + 1 < effects.Count)
            {
                if (!PropagateHeight(heightAt, queue, idx + 1, next))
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

        if (lastOp is not (VmOp.Ret or VmOp.Throw or VmOp.Br))
        {
            skipReason = VmSkipReasons.InvalidBytecode;
            tables.Rollback(checkpoint);
            return false;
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
        MethodDef method,
        IReadOnlyDictionary<MethodDef, int> virtualizedIds,
        VmMemberTables tables,
        List<byte> buffer,
        bool staticDispatchOnly,
        out int pop,
        out int push,
        out bool terminal,
        out Instruction? target,
        out IList<Instruction>? switchTargets,
        out string? skipReason,
        out VmOp op)
    {
        pop = 0;
        push = 0;
        terminal = false;
        target = null;
        switchTargets = null;
        skipReason = null;
        op = default;
        var codeName = instr.OpCode.Code;

        if (TryReadLdcI4(instr, out var i4))
            return WriteSimple(buffer, VmOp.LdcI4, 0, 1, out pop, out push, out op, WriteI32Action(i4));

        if (codeName is Code.Ldc_I8)
        {
            if (!TryReadI8(instr, out var i8))
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
            return WriteSimple(buffer, VmOp.LdcI8, 0, 1, out pop, out push, out op, b => WriteI64(b, i8));
        }

        if (codeName is Code.Ldc_R4)
        {
            if (!TryReadR4(instr, out var r4))
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
            return WriteSimple(buffer, VmOp.LdcR4, 0, 1, out pop, out push, out op, b => WriteI32(b, BitConverter.SingleToInt32Bits(r4)));
        }

        if (codeName is Code.Ldc_R8)
        {
            if (!TryReadR8(instr, out var r8))
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
            return WriteSimple(buffer, VmOp.LdcR8, 0, 1, out pop, out push, out op, b => WriteI64(b, BitConverter.DoubleToInt64Bits(r8)));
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

            if (utf8.Length > ushort.MaxValue)
                return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);

            buffer.Add((byte)VmOp.Ldstr);
            WriteU16(buffer, (ushort)utf8.Length);
            buffer.AddRange(utf8);
            pop = 0;
            push = 1;
            op = VmOp.Ldstr;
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
            case Code.Stelem_R4:
                return WriteSimple(buffer, VmOp.StelemR4, 3, 0, out pop, out push, out op);
            case Code.Stelem_R8:
                return WriteSimple(buffer, VmOp.StelemR8, 3, 0, out pop, out push, out op);
            case Code.Stelem_Ref:
                return WriteSimple(buffer, VmOp.StelemRef, 3, 0, out pop, out push, out op);
            default:
                return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        }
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

        if (instr.Operand is not IMethod called || IsUnsupportedGenericMember(called))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (called.MethodSig is null)
            return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
        if (!isCallvirt && IsVirtualInstance(called))
            return Fail(VmSkipReasons.VirtualBaseCall, out skipReason);
        if (!IsSupportedSignature(called.MethodSig, out var signatureReason))
            return Fail(signatureReason!, out skipReason);

        var argc = ParameterCount(called);
        if (argc > 255)
            return Fail(VmSkipReasons.IndexOutOfRange, out skipReason);

        pop = argc;
        push = ReturnsVoid(called) ? 0 : 1;

        if (!isCallvirt && called is MethodDef def && virtualizedIds.TryGetValue(def, out var id)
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

        if (instr.Operand is not IMethod ctor || IsUnsupportedGenericMember(ctor))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (IsValueType(ctor.DeclaringType))
            return Fail(VmSkipReasons.ValuetypeNewobj, out skipReason);
        if (ctor.MethodSig is null)
            return Fail(VmSkipReasons.InvalidBytecode, out skipReason);
        if (!IsSupportedSignature(ctor.MethodSig, out var ctorReason))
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
        if (instr.Operand is not IField field || IsUnsupportedGenericMember(field))
            return Fail(VmSkipReasons.UnsupportedOpcode, out skipReason);
        if (!IsSupportedType(field.FieldSig?.Type, out var fieldReason))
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

        // Nullable<T> and native int types have no representation in the VM: box/unbox/isinst/castclass
        // would fault on a present value and mishandle null.
        if (opcode is not VmOp.Newarr && (IsNullableType(type) || IsNativeIntType(type)))
            return Fail(VmSkipReasons.NonPrimitiveValuetype, out skipReason);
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

    private static bool IsUnsupportedGenericMember(IMemberRef member)
    {
        if (member is MethodSpec)
            return true;
        if (member is IMethod method && method.MethodSig is { GenParamCount: > 0 })
            return true;
        return IsGenericInstantiation(member.DeclaringType);
    }

    private static bool IsGenericInstantiation(ITypeDefOrRef? type)
    {
        while (type is not null)
        {
            if (type is TypeSpec spec)
            {
                var sig = spec.TypeSig?.RemovePinnedAndModifiers();
                if (sig is GenericInstSig)
                    return true;
                if (sig is TypeDefOrRefSig tdr)
                {
                    type = tdr.TypeDefOrRef;
                    continue;
                }

                return false;
            }

            if (type is TypeDef td)
                return td.HasGenericParameters;

            return type.NumberOfGenericParameters > 0;
        }

        return false;
    }

    /// <summary>
    /// A callee (or constructor) the VM can reach only through <c>MethodBase.Invoke</c>: reflection
    /// cannot pass or return byref/pointer/ref-struct values, and Nullable{T} is not representable.
    /// Unlike the method's own signature, an unresolved value type is not assumed to be a ref struct.
    /// </summary>
    private static bool IsSupportedSignature(MethodSig? sig, out string? reason)
    {
        reason = null;
        if (sig is null)
            return true;
        if ((sig.CallingConvention & CallingConvention.Mask) == CallingConvention.VarArg
            || (sig.ParamsAfterSentinel is not null && sig.ParamsAfterSentinel.Count > 0))
        {
            reason = VmSkipReasons.UnsupportedOpcode;
            return false;
        }
        if (!IsSupportedType(sig.RetType, out reason))
            return false;
        foreach (var param in sig.Params)
        {
            if (!IsSupportedType(param, out reason))
                return false;
        }

        return true;
    }

    private static bool IsSupportedType(TypeSig? sig, out string? reason)
    {
        reason = null;
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
            return true;
        if (sig.ElementType is ElementType.ByRef or ElementType.Ptr or ElementType.FnPtr or ElementType.TypedByRef
            || IsByRefLike(sig, assumeUnresolvedValueTypeIsByRefLike: false))
        {
            reason = VmSkipReasons.ByRef;
            return false;
        }

        if (sig.ElementType is ElementType.I or ElementType.U || IsNullableSig(sig))
        {
            reason = VmSkipReasons.NonPrimitiveValuetype;
            return false;
        }

        return true;
    }

    private static bool IsNullableSig(TypeSig? sig) =>
        sig?.RemovePinnedAndModifiers() is GenericInstSig generic
        && generic.GenericType?.TypeDefOrRef?.FullName == NullableFullName;

    private static bool IsNullableType(ITypeDefOrRef? type) =>
        type switch
        {
            null => false,
            TypeSpec spec => IsNullableSig(spec.TypeSig),
            _ => type.FullName == NullableFullName
        };

    private static bool IsNativeIntType(ITypeDefOrRef? type) =>
        type?.FullName is "System.IntPtr" or "System.UIntPtr";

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

    private static bool TryWriteLocalInit(CilBody body, List<byte> buffer, out int maxLocalIndex, out string? skipReason)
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
                case ElementType.I8 or ElementType.U8:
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
                    or ElementType.SZArray or ElementType.Array or ElementType.GenericInst:
                    buffer.Add((byte)VmOp.Ldnull);
                    break;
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

    private static bool IsForbiddenByRef(TypeSig? sig)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
            return false;
        if (sig.ElementType is ElementType.ByRef or ElementType.Ptr or ElementType.FnPtr or ElementType.TypedByRef)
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
        bool isValueType = false)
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

        if (!isValueType)
            return false;

        if (IsByRefLikeName(UTF8String.ToSystemStringOrEmpty(typeRef.Name)) ||
            IsByRefLikeFullName(typeRef.FullName))
            return true;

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

    private static bool IsNonPrimitiveValueType(TypeSig? sig)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
            return false;
        if (sig.ElementType is ElementType.Void)
            return false;
        if (IsPrimitiveFamily(sig.ElementType))
            return false;
        if (sig.ElementType is ElementType.Class or ElementType.Object or ElementType.String
            or ElementType.SZArray or ElementType.Array or ElementType.Var or ElementType.MVar)
            return false;
        if (sig is GenericInstSig generic)
            return generic.GenericType.IsValueType;
        return sig.IsValueType;
    }

    private static bool IsPrimitiveFamily(ElementType elementType) =>
        elementType is ElementType.I1 or ElementType.U1
            or ElementType.I2 or ElementType.U2
            or ElementType.I4 or ElementType.U4
            or ElementType.I8 or ElementType.U8
            or ElementType.R4 or ElementType.R8
            or ElementType.Boolean or ElementType.Char;

    private static bool IsValueType(ITypeDefOrRef? type)
    {
        if (type is null)
            return false;
        if (type.IsValueType)
            return true;
        return type is TypeSpec spec && spec.TypeSig is GenericInstSig generic && generic.GenericType.IsValueType;
    }

    private static bool IsVirtualInstance(IMethod called)
    {
        if (called.MethodSig is { HasThis: false })
            return false;
        var resolved = called.ResolveMethodDef();
        // An unresolved instance call (base.F() whose declaring type is not in this module)
        // must not be encoded as a plain call. The VM would dispatch it virtually and can recurse.
        if (resolved is null)
            return true;
        return resolved.IsVirtual && !resolved.IsFinal && !resolved.IsStatic;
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
