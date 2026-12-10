using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Obfuscates control flow with basic-block / linear-chunk state machines and opaque predicates.
/// </summary>
public class ControlFlowObfuscator : IObfuscator
{
    /// <summary>
    /// Extra stack headroom added to <see cref="CilBody.MaxStack"/> when <see cref="CilBody.KeepOldMaxStack"/>
    /// is preserved on a body with an existing positive <c>MaxStack</c>.
    /// </summary>
    private const int OpaquePredicateStackHeadroom = 4;

    private readonly ILogger<ControlFlowObfuscator> _logger;
    private readonly int? _seed;

    public ControlFlowObfuscator(ILogger<ControlFlowObfuscator> logger)
    {
        _logger = logger;
    }

    internal ControlFlowObfuscator(ILogger<ControlFlowObfuscator> logger, int seed)
    {
        _logger = logger;
        _seed = seed;
    }

    /// <inheritdoc/>
    public string Name => "ControlFlow";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.ControlFlow;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.ControlFlow.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.ControlFlow;
        var stats = new ObfuscationStatistics();
        var random = _seed.HasValue ? new Random(_seed.Value) : Random.Shared;

        _logger.LogDebug("Starting control flow obfuscation with mode {Mode}, intensity {Intensity}",
            settings.Mode, settings.Intensity);

        try
        {
            var predicateRefs = new PredicateRefs(module);
            foreach (var type in module.GetTypes())
            {
                if (!RuntimeInjection.ShouldFlattenControlFlow(context, type))
                {
                    _logger.LogDebug("Skipping control-flow flatten for {Type}", type.FullName);
                    continue;
                }
                var isHelper = RuntimeInjection.IsInjectedHelper(context, type);
                if (!isHelper && !ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.ControlFlow, context.Warnings))
                    continue;

                var intensity = isHelper ? 100 : settings.Intensity;

                foreach (var method in type.Methods)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!CanObfuscateMethod(method))
                        continue;
                    if (!isHelper && !ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.ControlFlow, context.Warnings))
                        continue;

                    try
                    {
                        var obfuscated = settings.Mode switch
                        {
                            ControlFlowMode.Switch => ApplySwitchFlattening(method, intensity, isHelper, random, predicateRefs),
                            ControlFlowMode.OpaquePredicate => ApplyOpaquePredicates(method, intensity, random, predicateRefs),
                            ControlFlowMode.Combined => ApplyCombined(method, intensity, isHelper, random, predicateRefs),
                            _ => throw new ArgumentOutOfRangeException(
                                nameof(settings.Mode), settings.Mode, "Unknown ControlFlowMode.")
                        };

                        if (obfuscated)
                        {
                            stats.MethodsControlFlowObfuscated++;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Flattening mutates the body in place (Clear + rebuild, or incremental
                        // inserts). A throw mid-mutation can leave unverifiable IL; do not report
                        // Success with a "skipped" method whose body is half-rewritten.
                        _logger.LogError("Failed to obfuscate a method ({ExceptionType})", ex.GetType().Name);
                        return Task.FromResult(ObfuscationResult.Failed(
                            $"Control flow obfuscation failed on {method.FullName}: {ex.Message}", ex));
                    }
                }
            }

            _logger.LogInformation("Obfuscated control flow in {Count} methods", stats.MethodsControlFlowObfuscated);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Control flow obfuscation failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Control flow obfuscation failed: {ex.Message}", ex));
        }
    }

    private bool CanObfuscateMethod(MethodDef method)
    {
        if (!method.HasBody)
            return false;

        if (method.Body.Instructions.Count < 5)
            return false;

        if (method.IsConstructor || method.IsStaticConstructor)
            return false;

        if (method.IsPinvokeImpl)
            return false;

        // calli trampolines (reference proxies) must stay a ldftn+calli+ret shape.
        foreach (var instr in method.Body.Instructions)
        {
            if (instr.OpCode == OpCodes.Calli)
                return false;
        }

        return true;
    }

    private static bool ApplySwitchFlattening(
        MethodDef method,
        int intensity,
        bool isHelper,
        Random random,
        PredicateRefs predicateRefs)
    {
        if (intensity <= 0)
            return false;

        var startIndex = 0;
        var hasEh = method.Body.HasExceptionHandlers;
        if (hasEh && !ControlFlowFlattener.TryGetLeadingEhPreambleEnd(method, out startIndex))
        {
            // Flattening rebuilds the body and would invalidate EH ranges. Opaque predicates
            // still raise the bar for try/catch/using/await methods.
            return ApplyOpaquePredicates(method, intensity, random, predicateRefs);
        }

        if (method.Body.Instructions.Count - startIndex < 10)
            return (isHelper || hasEh) && ApplyOpaquePredicates(method, intensity, random, predicateRefs);

        if (random.Next(100) >= intensity)
            return false;

        if (ControlFlowFlattener.Flatten(method, random, startIndex))
            return true;

        var instructions = method.Body.Instructions;
        var lastIndex = instructions.Count - 1;
        for (var i = startIndex; i < lastIndex; i++)
        {
            if (instructions[i].OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch
                or FlowControl.Return or FlowControl.Throw ||
                instructions[i].OpCode.Code == Code.Jmp)
            {
                return (isHelper || hasEh) && ApplyOpaquePredicates(method, intensity, random, predicateRefs);
            }
        }

        if (FlattenLinearMethod(method, random, startIndex))
            return true;

        return hasEh && ApplyOpaquePredicates(method, intensity, random, predicateRefs);
    }

    private static bool FlattenLinearMethod(MethodDef method, Random random, int startIndex = 0)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        var suffixCount = instructions.Count - startIndex;
        if (suffixCount < 8)
            return false;

        for (var i = startIndex; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode.Code is Code.Jmp or Code.Leave or Code.Leave_S or Code.Endfilter or Code.Endfinally)
                return false;
        }

        var ret = instructions.Last();
        if (ret.OpCode != OpCodes.Ret)
            return false;

        const int chunkSize = 4;
        var work = instructions.Skip(startIndex).Take(suffixCount - 1).ToList();
        if (work.Count < 4)
            return false;

        // The dispatcher is re-entered via `br dispatcher` between chunks, so every chunk boundary
        // that precedes such a branch MUST sit on an empty evaluation stack; otherwise the dispatcher
        // is reachable at differing stack depths and the JIT rejects the body as unverifiable.
        // Compute the running stack depth after each instruction and split only at depth 0.
        var hasReturnValue = method.ReturnType?.RemovePinnedAndModifiers()?.ElementType is { } retType &&
                             retType != ElementType.Void;
        var depthAfter = new int[work.Count];
        var depth = 0;
        foreach (var (instr, index) in work.Select((instr, index) => (instr, index)))
        {
            instr.CalculateStackUsage(hasReturnValue, out var pushes, out var pops);
            depth = pops < 0 ? pushes : depth - pops + pushes;
            if (depth < 0)
                return false; // unexpected underflow — refuse rather than emit invalid IL
            depthAfter[index] = depth;
        }

        // Greedily group instructions into chunks that each end on an empty stack (targeting chunkSize).
        // The final trailing segment falls through to `ret` and need not end on an empty stack (it may
        // carry the single return value that ret consumes). Prefix opcodes (volatile., constrained.,
        // tail., ...) have stack delta 0, so never split after one — the prefix must stay glued to
        // the instruction it modifies.
        var chunks = new List<List<Instruction>>();
        var current = new List<Instruction>();
        for (var i = 0; i < work.Count; i++)
        {
            current.Add(work[i]);
            if (depthAfter[i] == 0 &&
                current.Count >= chunkSize &&
                i + 1 < work.Count &&
                work[i].OpCode.FlowControl != FlowControl.Meta &&
                !ControlFlowFlattener.HasTailPrefixBefore(work, i))
            {
                chunks.Add(current);
                current = new List<Instruction>();
            }
        }
        if (current.Count > 0)
            chunks.Add(current);

        // Flattening only adds value with multiple chunks. Leave the method untouched unless there
        // are at least two chunks (an empty-stack boundary at or after chunkSize instructions).
        if (chunks.Count < 2)
            return false;

        // Keep the trailing ret inside the final logical chunk so shuffling physical chunk order
        // never separates a tail. call from ret or leaves a fallthrough off the end.
        chunks[^1].Add(ret);

        var exits = new ControlFlowFlattener.BlockExit[chunks.Count];
        for (var c = 0; c < chunks.Count; c++)
        {
            exits[c] = c + 1 < chunks.Count
                ? new ControlFlowFlattener.BlockExit(ControlFlowFlattener.BlockExitKind.Fallthrough, TargetBlock: c + 1)
                : new ControlFlowFlattener.BlockExit(ControlFlowFlattener.BlockExitKind.ReturnOrThrow);
        }

        return ControlFlowFlattener.FlattenPreparedBlocks(method, chunks, exits, random, startIndex);
    }

    private static bool ApplyOpaquePredicates(
        MethodDef method,
        int intensity,
        Random random,
        PredicateRefs predicateRefs)
    {
        if (intensity <= 0)
            return false;

        var body = method.Body;
        var instructions = body.Instructions;
        var depthBefore = ControlFlowFlattener.ComputeDepthBefore(method);
        if (depthBefore == null)
            return false;

        var startIndex = 0;
        if (body.HasExceptionHandlers &&
            body.ExceptionHandlers.All(static eh => eh.HandlerType == ExceptionHandlerType.Filter) &&
            ControlFlowFlattener.TryGetLeadingEhPreambleEnd(method, out var preambleEnd) &&
            instructions.Count - preambleEnd > 2)
        {
            startIndex = preambleEnd;
        }

        // Insert opaque predicates only at reachable zero-stack-depth points that are neither
        // immediately after a prefix/unconditional transfer, between a tail. call and ret,
        // nor on an EH boundary.
        var clampedIntensity = Math.Clamp(intensity, 1, 100);
        var positions = new List<int>();
        for (var i = startIndex; i < instructions.Count - 1; i++)
        {
            if (depthBefore[i] != 0)
                continue;

            if (i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1]))
                continue;

            if (i > 0 && IsUnconditionalTransfer(instructions[i - 1]))
                continue;

            if (ControlFlowFlattener.IsTailCallReturnBoundary(instructions, i))
                continue;

            if (IsExceptionHandlerBoundary(body, instructions[i]))
                continue;

            if (random.Next(100) < clampedIntensity)
            {
                positions.Add(i);
            }
        }

        if (positions.Count == 0)
            return false;

        var liveIntVars = CollectLiveInt32Vars(method);

        body.SimplifyBranches();

        var insertCount = 0;
        // Insert in reverse order to maintain indices
        for (var p = positions.Count - 1; p >= 0; p--)
        {
            var pos = positions[p];
            if (pos >= instructions.Count)
                continue;

            InsertOpaquePredicate(method, pos, random, predicateRefs, liveIntVars);
            insertCount++;
        }

        body.OptimizeBranches();

        if (insertCount > 0)
        {
            if (body.MaxStack == 0)
            {
                body.KeepOldMaxStack = false;
            }
            else if (body.KeepOldMaxStack)
            {
                body.MaxStack = (ushort)Math.Min(ushort.MaxValue, Math.Max(body.MaxStack + OpaquePredicateStackHeadroom, 8));
            }
        }

        body.UpdateInstructionOffsets();
        return insertCount > 0;
    }

    private static bool IsUnconditionalTransfer(Instruction instr) =>
        instr.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw ||
        instr.OpCode.Code == Code.Jmp ||
        instr.OpCode == OpCodes.Switch;

    private static bool ApplyCombined(
        MethodDef method,
        int intensity,
        bool isHelper,
        Random random,
        PredicateRefs predicateRefs)
    {
        var result1 = ApplySwitchFlattening(method, intensity, isHelper, random, predicateRefs);
        var result2 = ApplyOpaquePredicates(method, isHelper ? intensity : intensity / 2, random, predicateRefs);
        return result1 || result2;
    }

    private static bool IsExceptionHandlerBoundary(CilBody body, Instruction instruction)
    {
        foreach (var eh in body.ExceptionHandlers)
        {
            if (eh.TryStart == instruction || eh.TryEnd == instruction ||
                eh.HandlerStart == instruction || eh.HandlerEnd == instruction ||
                eh.FilterStart == instruction)
            {
                return true;
            }
        }

        return false;
    }

    private static List<object> CollectLiveInt32Vars(MethodDef method)
    {
        var result = new List<object>();
        foreach (var param in method.Parameters)
        {
            if (param.IsHiddenThisParameter)
                continue;
            if (param.Type.RemovePinnedAndModifiers()?.ElementType == ElementType.I4)
                result.Add(param);
        }

        if (method.Body.InitLocals)
        {
            foreach (var local in method.Body.Variables)
            {
                if (local.Type.RemovePinnedAndModifiers()?.ElementType == ElementType.I4)
                    result.Add(local);
            }
        }

        return result;
    }

    private static Instruction CreateLoadInt32Var(object variable) => variable switch
    {
        Parameter parameter => parameter.Index switch
        {
            0 => Instruction.Create(OpCodes.Ldarg_0),
            1 => Instruction.Create(OpCodes.Ldarg_1),
            2 => Instruction.Create(OpCodes.Ldarg_2),
            3 => Instruction.Create(OpCodes.Ldarg_3),
            <= byte.MaxValue => Instruction.Create(OpCodes.Ldarg_S, parameter),
            _ => Instruction.Create(OpCodes.Ldarg, parameter)
        },
        Local local => Instruction.Create(OpCodes.Ldloc, local),
        _ => throw new InvalidOperationException("Unexpected variable type for opaque predicate.")
    };

    private static void InsertOpaquePredicate(
        MethodDef method,
        int position,
        Random random,
        PredicateRefs refs,
        IReadOnlyList<object> liveIntVars)
    {
        var instructions = method.Body.Instructions;
        var target = instructions[position];

        // Non-convergent trap arm so branch-equivalence simplifiers cannot fold both arms to target.
        var trap = new[]
        {
            Instruction.Create(OpCodes.Newobj, refs.InvalidOperationExceptionCtor),
            Instruction.Create(OpCodes.Throw)
        };

        var liveVariant = refs.HasTickCount64 ? 8 : 7;
        var formCount = liveVariant + (liveIntVars.Count > 0 ? 1 : 0);
        var variant = random.Next(formCount);

        Instruction[] predicate;
        if (variant == liveVariant)
        {
            // ((v * (v + 1)) & 1) == 0 holds for all Int32 in unchecked two's-complement arithmetic.
            var variable = liveIntVars[random.Next(liveIntVars.Count)];
            predicate =
            [
                CreateLoadInt32Var(variable),
                Instruction.Create(OpCodes.Dup),
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.Add),
                Instruction.Create(OpCodes.Mul),
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.And),
                Instruction.Create(OpCodes.Brfalse, target)
            ];
        }
        else
        {
            predicate = variant switch
            {
                0 =>
                [
                    Instruction.Create(OpCodes.Call, refs.TickCount),
                    Instruction.Create(OpCodes.Dup),
                    Instruction.Create(OpCodes.Not),
                    Instruction.Create(OpCodes.Or),
                    Instruction.Create(OpCodes.Ldc_I4_M1),
                    Instruction.Create(OpCodes.Ceq),
                    Instruction.Create(OpCodes.Brtrue, target)
                ],
                1 =>
                [
                    Instruction.Create(OpCodes.Call, refs.TickCount),
                    Instruction.Create(OpCodes.Dup),
                    Instruction.Create(OpCodes.Xor),
                    Instruction.Create(OpCodes.Brfalse, target)
                ],
                2 =>
                [
                    Instruction.Create(OpCodes.Call, refs.TickCount),
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Or),
                    Instruction.Create(OpCodes.Brtrue, target)
                ],
                3 =>
                [
                    Instruction.Create(OpCodes.Call, refs.TickCount),
                    Instruction.Create(OpCodes.Dup),
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Add),
                    Instruction.Create(OpCodes.Mul),
                    Instruction.Create(OpCodes.Ldc_I4_2),
                    Instruction.Create(OpCodes.Rem),
                    Instruction.Create(OpCodes.Brfalse, target)
                ],
                4 =>
                [
                    Instruction.Create(OpCodes.Call, refs.ProcessorCount),
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Or),
                    Instruction.Create(OpCodes.Brtrue, target)
                ],
                5 =>
                [
                    Instruction.Create(OpCodes.Call, refs.ThreadId),
                    Instruction.Create(OpCodes.Dup),
                    Instruction.Create(OpCodes.Xor),
                    Instruction.Create(OpCodes.Brfalse, target)
                ],
                6 =>
                [
                    Instruction.Create(OpCodes.Call, refs.MaxGeneration),
                    Instruction.Create(OpCodes.Ldc_I4_0),
                    Instruction.Create(OpCodes.Clt),
                    Instruction.Create(OpCodes.Brfalse, target)
                ],
                _ =>
                [
                    Instruction.Create(OpCodes.Call, refs.TickCount64),
                    Instruction.Create(OpCodes.Dup),
                    Instruction.Create(OpCodes.Xor),
                    Instruction.Create(OpCodes.Conv_I4),
                    Instruction.Create(OpCodes.Brfalse, target)
                ]
            };
        }

        var inserted = predicate.Concat(trap).ToArray();
        for (var i = inserted.Length - 1; i >= 0; i--)
            instructions.Insert(position, inserted[i]);
    }

    private sealed class PredicateRefs(ModuleDef module)
    {
        private ITypeDefOrRef? _env;
        private ITypeDefOrRef? _gc;
        private ITypeDefOrRef? _invalidOpEx;
        private MemberRefUser? _tickCount;
        private MemberRefUser? _processorCount;
        private MemberRefUser? _threadId;
        private MemberRefUser? _tickCount64;
        private MemberRefUser? _maxGeneration;
        private MemberRefUser? _invalidOpExCtor;

        public bool HasTickCount64 { get; } = FrameworkReferences.SupportsTickCount64(module);

        private ITypeDefOrRef Env => _env ??= FrameworkReferences.Type(module, "System", "Environment");

        public MemberRefUser TickCount => _tickCount ??= CreateInt32Getter("get_TickCount", Env);
        public MemberRefUser ProcessorCount => _processorCount ??= CreateInt32Getter("get_ProcessorCount", Env);
        public MemberRefUser ThreadId => _threadId ??= CreateInt32Getter("get_CurrentManagedThreadId", Env);

        public MemberRefUser TickCount64 => _tickCount64 ??= new MemberRefUser(
            module,
            "get_TickCount64",
            MethodSig.CreateStatic(module.CorLibTypes.Int64),
            Env);

        public MemberRefUser MaxGeneration => _maxGeneration ??= CreateInt32Getter(
            "get_MaxGeneration",
            _gc ??= FrameworkReferences.Type(module, "System", "GC"));

        public MemberRefUser InvalidOperationExceptionCtor => _invalidOpExCtor ??= new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            _invalidOpEx ??= FrameworkReferences.Type(module, "System", "InvalidOperationException"));

        private MemberRefUser CreateInt32Getter(string name, ITypeDefOrRef declaringType) =>
            new(module, name, MethodSig.CreateStatic(module.CorLibTypes.Int32), declaringType);
    }
}
