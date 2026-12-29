using System.Security.Cryptography;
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
        var random = _seed.HasValue ? new Random(_seed.Value) : ObfyRandom.CreateRandom();

        _logger.LogDebug("Starting control flow obfuscation with mode {Mode}, intensity {Intensity}",
            settings.Mode, settings.Intensity);

        try
        {
            var obfuscatedMethods = new HashSet<MethodDef>();
            var outlinedHelpers = new HashSet<MethodDef>();
            if (settings.OutlineMethods)
            {
                ApplyMethodOutlining(module, context, settings, stats, obfuscatedMethods, outlinedHelpers, cancellationToken);
            }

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

                foreach (var method in type.Methods.ToList())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (context.OffloadedNativeMethods.Contains(method))
                        continue;
                    if (!CanObfuscateMethod(method))
                        continue;
                    if (!isHelper && !outlinedHelpers.Contains(method) &&
                        !ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.ControlFlow, context.Warnings))
                    {
                        continue;
                    }

                    try
                    {
                        var methodIntensity = !isHelper && ObfuscationAttributeRules.TryGetControlFlowIntensity(method, out var overrideIntensity)
                            ? overrideIntensity
                            : intensity;
                        var obfuscated = settings.Mode switch
                        {
                            ControlFlowMode.Switch => ApplySwitchFlattening(method, methodIntensity, isHelper, random, predicateRefs),
                            ControlFlowMode.OpaquePredicate => ApplyOpaquePredicates(method, methodIntensity, random, predicateRefs),
                            ControlFlowMode.Combined => ApplyCombined(method, methodIntensity, isHelper, random, predicateRefs),
                            _ => throw new ArgumentOutOfRangeException(
                                nameof(settings.Mode), settings.Mode, "Unknown ControlFlowMode.")
                        };

                        if (obfuscated)
                        {
                            obfuscatedMethods.Add(method);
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

            stats.MethodsControlFlowObfuscated = obfuscatedMethods.Count;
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
            if (random.Next(100) < intensity && ControlFlowFlattener.TryFlattenEhRegions(method, random))
                return true;

            // Fallback to opaque predicates when no inner EH region is safely flattenable.
            return ApplyOpaquePredicates(method, intensity, random, predicateRefs);
        }

        if (method.Body.Instructions.Count - startIndex < 10)
        {
            if (hasEh && random.Next(100) < intensity && ControlFlowFlattener.TryFlattenEhRegions(method, random))
                return true;

            return (isHelper || hasEh) && ApplyOpaquePredicates(method, intensity, random, predicateRefs);
        }

        if (random.Next(100) >= intensity)
            return false;

        if (ControlFlowFlattener.Flatten(method, random, startIndex))
            return true;

        var instructions = method.Body.Instructions;
        var lastIndex = instructions.Count - 1;
        var hasControlTransfer = false;
        for (var i = startIndex; i < lastIndex; i++)
        {
            if (instructions[i].OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch
                or FlowControl.Return or FlowControl.Throw ||
                instructions[i].OpCode.Code == Code.Jmp)
            {
                hasControlTransfer = true;
                break;
            }
        }

        if (!hasControlTransfer && FlattenLinearMethod(method, random, startIndex))
            return true;

        if (hasEh && ControlFlowFlattener.TryFlattenEhRegions(method, random))
            return true;

        return (isHelper || hasEh) && ApplyOpaquePredicates(method, intensity, random, predicateRefs);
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

        if (!ControlFlowFlattener.TryBuildLinearBlocks(
                method,
                instructions,
                startIndex,
                instructions.Count - 1,
                ret,
                chunkSize: 4,
                out var chunks,
                out var exits))
        {
            return false;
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

        var liveIntVars = CollectLiveIntegerVars(method);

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

    private static List<(object Variable, bool IsInt64)> CollectLiveIntegerVars(MethodDef method)
    {
        var result = new List<(object, bool)>();
        foreach (var param in method.Parameters)
        {
            if (param.IsHiddenThisParameter)
                continue;
            var et = param.Type.RemovePinnedAndModifiers()?.ElementType;
            if (et is ElementType.I4 or ElementType.U4)
                result.Add((param, false));
            else if (et is ElementType.I8 or ElementType.U8)
                result.Add((param, true));
        }

        if (method.Body.InitLocals)
        {
            foreach (var local in method.Body.Variables)
            {
                var et = local.Type.RemovePinnedAndModifiers()?.ElementType;
                if (et is ElementType.I4 or ElementType.U4)
                    result.Add((local, false));
                else if (et is ElementType.I8 or ElementType.U8)
                    result.Add((local, true));
            }
        }

        return result;
    }

    private static void EmitLoadInt32Value(List<Instruction> list, object variable, bool isInt64)
    {
        list.Add(variable switch
        {
            Parameter parameter => CreateLoadParameter(parameter),
            Local local => Instruction.Create(OpCodes.Ldloc, local),
            _ => throw new InvalidOperationException("Unexpected variable type for opaque predicate.")
        });
        if (isInt64)
            list.Add(Instruction.Create(OpCodes.Conv_I4));
    }

    private static Instruction CreateLoadParameter(Parameter parameter) => parameter.Index switch
    {
        0 => Instruction.Create(OpCodes.Ldarg_0),
        1 => Instruction.Create(OpCodes.Ldarg_1),
        2 => Instruction.Create(OpCodes.Ldarg_2),
        3 => Instruction.Create(OpCodes.Ldarg_3),
        <= byte.MaxValue => Instruction.Create(OpCodes.Ldarg_S, parameter),
        _ => Instruction.Create(OpCodes.Ldarg, parameter)
    };

    private static Instruction CreateStoreParameter(Parameter parameter) =>
        parameter.Index <= byte.MaxValue
            ? Instruction.Create(OpCodes.Starg_S, parameter)
            : Instruction.Create(OpCodes.Starg, parameter);

    private static void InsertOpaquePredicate(
        MethodDef method,
        int position,
        Random random,
        PredicateRefs refs,
        IReadOnlyList<(object Variable, bool IsInt64)> liveIntVars)
    {
        var instructions = method.Body.Instructions;
        var target = instructions[position];

        // AUD-015: Diversified non-convergent trap arms (no uniform InvalidOperationException fingerprint).
        var trap = BuildDiversifiedOpaqueTrap(refs, random);

        // Prefer data-dependent predicates over live variables whenever available;
        // otherwise seed non-trivial mod-2^32 algebraic predicates from runtime getters.
        var predicate = new List<Instruction>(20);
        if (liveIntVars.Count > 0 && random.Next(100) < 85)
        {
            EmitDataDependentPredicate(predicate, liveIntVars, target, random);
        }
        else
        {
            EmitRuntimeNumberTheoreticPredicate(predicate, refs, target, random);
        }

        var inserted = new Instruction[predicate.Count + trap.Length];
        predicate.CopyTo(inserted, 0);
        Array.Copy(trap, 0, inserted, predicate.Count, trap.Length);
        for (var i = inserted.Length - 1; i >= 0; i--)
            instructions.Insert(position, inserted[i]);
    }

    private static Instruction[] BuildDiversifiedOpaqueTrap(PredicateRefs refs, Random random)
    {
        var ctor = refs.PickTrapCtor(random);
        var k1 = random.Next(0x100, 0x7FFF0000);
        var k2 = random.Next(0x100, 0x7FFF0000);
        return (random.Next(3)) switch
        {
            0 =>
            [
                Instruction.Create(OpCodes.Newobj, ctor),
                Instruction.Create(OpCodes.Throw)
            ],
            1 =>
            [
                Instruction.CreateLdcI4(k1),
                Instruction.CreateLdcI4(k2),
                Instruction.Create(OpCodes.Xor),
                Instruction.Create(OpCodes.Pop),
                Instruction.Create(OpCodes.Newobj, ctor),
                Instruction.Create(OpCodes.Throw)
            ],
            _ =>
            [
                Instruction.CreateLdcI4(k1),
                Instruction.Create(OpCodes.Dup),
                Instruction.Create(OpCodes.Mul),
                Instruction.Create(OpCodes.Pop),
                Instruction.Create(OpCodes.Newobj, ctor),
                Instruction.Create(OpCodes.Throw)
            ]
        };
    }

    private static void EmitDataDependentPredicate(
        List<Instruction> predicate,
        IReadOnlyList<(object Variable, bool IsInt64)> liveIntVars,
        Instruction target,
        Random random)
    {
        var (v, is64) = liveIntVars[random.Next(liveIntVars.Count)];
        var maxVariant = liveIntVars.Count >= 2 ? 6 : 5;
        var variant = random.Next(maxVariant);

        switch (variant)
        {
            case 0:
                // ((v * (v + 1)) & 1) == 0 for all Int32 mod 2^32.
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.Create(OpCodes.Dup));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Add));
                predicate.Add(Instruction.Create(OpCodes.Mul));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Brfalse, target));
                break;

            case 1:
                // Odd square invariant: ((((v | 1) * (v | 1)) - 1) & 7) == 0 for all Int32 mod 2^32.
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Or));
                predicate.Add(Instruction.Create(OpCodes.Dup));
                predicate.Add(Instruction.Create(OpCodes.Mul));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Sub));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_7));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Brfalse, target));
                break;

            case 2:
                // Quadratic residue mod 4: ((v * v) & 2) == 0 for all Int32 mod 2^32.
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.Create(OpCodes.Dup));
                predicate.Add(Instruction.Create(OpCodes.Mul));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_2));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Brfalse, target));
                break;

            case 3:
            {
                // Disjoint-bit partition invariant: (((v & m) + (v & ~m)) ^ v) == 0 for any random mask m.
                var mask = unchecked((int)(uint)random.Next(0x01010101, int.MaxValue));
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.CreateLdcI4(mask));
                predicate.Add(Instruction.Create(OpCodes.And));
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.CreateLdcI4(~mask));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Add));
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.Create(OpCodes.Xor));
                predicate.Add(Instruction.Create(OpCodes.Brfalse, target));
                break;
            }

            case 4:
            {
                // Single-variable MBA identity: ((v ^ c) + ((v & c) << 1)) == ((v | c) + (v & c)) for any random c.
                var c = unchecked((int)(uint)random.Next(0x1001, int.MaxValue));
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.CreateLdcI4(c));
                predicate.Add(Instruction.Create(OpCodes.Xor));
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.CreateLdcI4(c));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Shl));
                predicate.Add(Instruction.Create(OpCodes.Add));
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.CreateLdcI4(c));
                predicate.Add(Instruction.Create(OpCodes.Or));
                EmitLoadInt32Value(predicate, v, is64);
                predicate.Add(Instruction.CreateLdcI4(c));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Add));
                predicate.Add(Instruction.Create(OpCodes.Beq, target));
                break;
            }

            default:
            {
                // Two-variable MBA invariant: ((a ^ b) + ((a & b) << 1)) == (a + b).
                var idxA = random.Next(liveIntVars.Count);
                var idxB = (idxA + 1 + random.Next(liveIntVars.Count - 1)) % liveIntVars.Count;
                var (vA, is64A) = liveIntVars[idxA];
                var (vB, is64B) = liveIntVars[idxB];
                EmitLoadInt32Value(predicate, vA, is64A);
                EmitLoadInt32Value(predicate, vB, is64B);
                predicate.Add(Instruction.Create(OpCodes.Xor));
                EmitLoadInt32Value(predicate, vA, is64A);
                EmitLoadInt32Value(predicate, vB, is64B);
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Shl));
                predicate.Add(Instruction.Create(OpCodes.Add));
                EmitLoadInt32Value(predicate, vA, is64A);
                EmitLoadInt32Value(predicate, vB, is64B);
                predicate.Add(Instruction.Create(OpCodes.Add));
                predicate.Add(Instruction.Create(OpCodes.Beq, target));
                break;
            }
        }
    }

    private static void EmitRuntimeNumberTheoreticPredicate(
        List<Instruction> predicate,
        PredicateRefs refs,
        Instruction target,
        Random random)
    {
        var sourceCount = refs.HasTickCount64 ? 4 : 3;
        switch (random.Next(sourceCount))
        {
            case 0:
                predicate.Add(Instruction.Create(OpCodes.Call, refs.TickCount));
                break;
            case 1:
                predicate.Add(Instruction.Create(OpCodes.Call, refs.ThreadId));
                break;
            case 2:
                predicate.Add(Instruction.Create(OpCodes.Call, refs.ProcessorCount));
                break;
            default:
                predicate.Add(Instruction.Create(OpCodes.Call, refs.TickCount64));
                predicate.Add(Instruction.Create(OpCodes.Conv_I4));
                break;
        }

        switch (random.Next(4))
        {
            case 0:
                // ((r * (r + 1)) & 1) == 0
                predicate.Add(Instruction.Create(OpCodes.Dup));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Add));
                predicate.Add(Instruction.Create(OpCodes.Mul));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Brfalse, target));
                break;
            case 1:
                // ((((r | 1) * (r | 1)) - 1) & 7) == 0
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Or));
                predicate.Add(Instruction.Create(OpCodes.Dup));
                predicate.Add(Instruction.Create(OpCodes.Mul));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Sub));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_7));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Brfalse, target));
                break;
            case 2:
                // ((r * r) & 2) == 0
                predicate.Add(Instruction.Create(OpCodes.Dup));
                predicate.Add(Instruction.Create(OpCodes.Mul));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_2));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Brfalse, target));
                break;
            default:
                // (((r | 1) * (r | 1)) & 7) == 1
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Or));
                predicate.Add(Instruction.Create(OpCodes.Dup));
                predicate.Add(Instruction.Create(OpCodes.Mul));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_7));
                predicate.Add(Instruction.Create(OpCodes.And));
                predicate.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                predicate.Add(Instruction.Create(OpCodes.Beq, target));
                break;
        }
    }

    private sealed class PredicateRefs(ModuleDef module)
    {
        private ITypeDefOrRef? _env;
        private MemberRefUser? _tickCount;
        private MemberRefUser? _processorCount;
        private MemberRefUser? _threadId;
        private MemberRefUser? _tickCount64;
        private MemberRefUser[]? _trapCtors;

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

        public MemberRefUser PickTrapCtor(Random random)
        {
            _trapCtors ??=
            [
                CreateDefaultExCtor("InvalidOperationException"),
                CreateDefaultExCtor("ArgumentOutOfRangeException"),
                CreateDefaultExCtor("NotSupportedException"),
                CreateDefaultExCtor("FormatException")
            ];
            return _trapCtors[random.Next(_trapCtors.Length)];
        }

        private MemberRefUser CreateDefaultExCtor(string exName) => new(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            FrameworkReferences.Type(module, "System", exName));

        private MemberRefUser CreateInt32Getter(string name, ITypeDefOrRef declaringType) =>
            new(module, name, MethodSig.CreateStatic(module.CorLibTypes.Int32), declaringType);
    }

    #region Method Outlining (OBF-035)

    private const int MaxOutlinedSlicesPerMethod = 4;
    private const int MaxOutlinedParameters = 6;
    private const int MinOutlinedSliceInstructions = 3;

    private readonly record struct OutlineInstructionInfo(
        bool Eligible,
        Parameter? Param,
        Local? Local,
        bool IsLocalWrite,
        bool IsMeaningfulOp);

    private readonly record struct OutlineSlice(
        int Start,
        int End,
        IReadOnlyList<Parameter> ReadOnlyParams,
        IReadOnlyList<Local> ReadOnlyLocals,
        IReadOnlyList<Local> WrittenLocals);

    private static void ApplyMethodOutlining(
        ModuleDef module,
        PipelineContext context,
        ControlFlowSettings settings,
        ObfuscationStatistics stats,
        HashSet<MethodDef> obfuscatedMethods,
        HashSet<MethodDef> outlinedHelpers,
        CancellationToken cancellationToken)
    {
        _ = settings;
        _ = stats;

        foreach (var type in module.GetTypes().ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!CanOutlineType(context, type))
                continue;

            var usedNames = new HashSet<string>(type.Methods.Select(static m => m.Name.String), StringComparer.Ordinal);
            var outlineCounter = 0;

            foreach (var method in type.Methods.ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (context.OffloadedNativeMethods.Contains(method))
                    continue;
                if (!CanOutlineMethod(method))
                    continue;
                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.ControlFlow, context.Warnings))
                    continue;

                var slices = FindEligibleOutlineSlices(method);
                if (slices.Count == 0)
                    continue;

                var callerBody = method.Body;
                callerBody.SimplifyBranches();
                var hasLocalloc = callerBody.Instructions.Any(static i => i.OpCode.Code == Code.Localloc);

                // Apply slices from back to front so earlier indices stay valid; mutating
                // instructions[slice.Start] in-place preserves any branch targeting slice.Start.
                for (var s = slices.Count - 1; s >= 0; s--)
                {
                    var slice = slices[s];
                    string helperName;
                    do
                    {
                        helperName = $"<ObfyOutline>{outlineCounter++}";
                    }
                    while (!usedNames.Add(helperName));

                    var helper = OutlineSliceIntoHelper(module, method, slice, helperName);
                    type.Methods.Add(helper);
                    outlinedHelpers.Add(helper);
                }

                callerBody.KeepOldMaxStack = false;
                if (!hasLocalloc && callerBody.Variables.Count > 0)
                    callerBody.InitLocals = true;
                callerBody.OptimizeBranches();
                callerBody.UpdateInstructionOffsets();

                obfuscatedMethods.Add(method);
            }
        }
    }

    private static bool CanOutlineType(PipelineContext context, TypeDef type)
    {
        if (RuntimeInjection.IsInjectedHelper(context, type))
            return false;
        if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.ControlFlow, context.Warnings))
            return false;
        if (type.IsGlobalModuleType || type.HasGenericParameters || type.IsInterface)
            return false;
        if (IsRefLikeTypeDef(type))
            return false;

        return true;
    }

    private static bool CanOutlineMethod(MethodDef method)
    {
        if (!method.HasBody || method.Body.HasExceptionHandlers)
            return false;

        if (method.Body.Instructions.Count < 6)
            return false;

        if (method.IsConstructor || method.IsStaticConstructor)
            return false;

        if (method.HasGenericParameters || method.DeclaringType is { HasGenericParameters: true })
            return false;

        if (method.IsPinvokeImpl || method.IsAbstract || method.IsNative || method.IsUnmanaged || method.IsRuntime)
            return false;

        if (method.MethodSig is null || (method.MethodSig.CallingConvention & CallingConvention.Mask) == CallingConvention.VarArg)
            return false;

        foreach (var instr in method.Body.Instructions)
        {
            if (instr.OpCode == OpCodes.Calli)
                return false;
        }

        return true;
    }

    private static List<OutlineSlice> FindEligibleOutlineSlices(MethodDef method)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        var depthBefore = ControlFlowFlattener.ComputeDepthBefore(method);
        if (depthBefore is null || depthBefore.Length != instructions.Count)
            return [];

        var indexOf = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
            indexOf[instructions[i]] = i;

        var minSource = new int[instructions.Count];
        var maxSource = new int[instructions.Count];
        Array.Fill(minSource, int.MaxValue);
        Array.Fill(maxSource, -1);

        var targetsOf = new int[instructions.Count][];
        for (var i = 0; i < instructions.Count; i++)
        {
            var instr = instructions[i];
            if (instr.Operand is Instruction target)
            {
                if (!indexOf.TryGetValue(target, out var tidx))
                    return [];
                targetsOf[i] = [tidx];
                if (i < minSource[tidx]) minSource[tidx] = i;
                if (i > maxSource[tidx]) maxSource[tidx] = i;
            }
            else if (instr.Operand is IList<Instruction> switchTargets)
            {
                var list = new int[switchTargets.Count];
                for (var t = 0; t < switchTargets.Count; t++)
                {
                    var sw = switchTargets[t];
                    if (sw is null || !indexOf.TryGetValue(sw, out var tidx))
                        return [];
                    list[t] = tidx;
                    if (i < minSource[tidx]) minSource[tidx] = i;
                    if (i > maxSource[tidx]) maxSource[tidx] = i;
                }

                targetsOf[i] = list;
            }
            else
            {
                targetsOf[i] = Array.Empty<int>();
            }
        }

        var analyzed = new OutlineInstructionInfo[instructions.Count];
        for (var i = 0; i < instructions.Count; i++)
        {
            analyzed[i] = depthBefore[i] == ControlFlowFlattener.UnreachableDepth
                ? default
                : AnalyzeOutlineInstruction(method, instructions[i]);
        }

        var slices = new List<OutlineSlice>();
        var cursor = 0;
        while (cursor <= instructions.Count - MinOutlinedSliceInstructions && slices.Count < MaxOutlinedSlicesPerMethod)
        {
            if (depthBefore[cursor] != 0 ||
                (cursor > 0 && ObfuscatorHelpers.IsPrefix(instructions[cursor - 1])))
            {
                cursor++;
                continue;
            }

            if (TryFindLongestSliceFrom(
                    instructions, depthBefore, minSource, maxSource, targetsOf, analyzed, cursor, out var best))
            {
                slices.Add(best);
                cursor = best.End;
            }
            else
            {
                cursor++;
            }
        }

        return slices;
    }

    private static bool TryFindLongestSliceFrom(
        IList<Instruction> instructions,
        int[] depthBefore,
        int[] minSource,
        int[] maxSource,
        int[][] targetsOf,
        OutlineInstructionInfo[] analyzed,
        int start,
        out OutlineSlice bestSlice)
    {
        bestSlice = default;
        var found = false;

        var maxInternalTarget = start;
        var maxInteriorIncomingSource = -1;
        var nonNopCount = 0;
        var hasMeaningfulOp = false;

        var referencedParams = new List<Parameter>();
        var referencedParamSet = new HashSet<Parameter>();
        var referencedLocals = new List<Local>();
        var referencedLocalSet = new HashSet<Local>();
        var writtenLocalSet = new HashSet<Local>();

        for (var k = start; k < instructions.Count; k++)
        {
            if (k > start)
            {
                if (k - start >= MinOutlinedSliceInstructions &&
                    nonNopCount >= MinOutlinedSliceInstructions &&
                    hasMeaningfulOp &&
                    depthBefore[k] == 0 &&
                    !ObfuscatorHelpers.IsPrefix(instructions[k - 1]) &&
                    !ControlFlowFlattener.IsTailCallReturnBoundary(instructions, k) &&
                    instructions[k - 1].OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) &&
                    instructions[k - 1].OpCode.Code != Code.Jmp &&
                    maxInternalTarget < k &&
                    maxInteriorIncomingSource < k)
                {
                    var roLocals = new List<Local>();
                    var wrLocals = new List<Local>();
                    foreach (var loc in referencedLocals)
                    {
                        if (writtenLocalSet.Contains(loc))
                            wrLocals.Add(loc);
                        else
                            roLocals.Add(loc);
                    }

                    bestSlice = new OutlineSlice(
                        start,
                        k,
                        referencedParams.ToArray(),
                        roLocals,
                        wrLocals);
                    found = true;
                }

                // k cannot become an interior instruction of [start .. >= k+1) if an instruction before start jumps to k.
                if (minSource[k] < start)
                    break;
                if (maxSource[k] > maxInteriorIncomingSource)
                    maxInteriorIncomingSource = maxSource[k];
            }

            var info = analyzed[k];
            if (!info.Eligible)
                break;

            var targets = targetsOf[k];
            var branchesOutsideBeforeStart = false;
            for (var t = 0; t < targets.Length; t++)
            {
                var targetIdx = targets[t];
                if (targetIdx < start)
                {
                    branchesOutsideBeforeStart = true;
                    break;
                }

                if (targetIdx > maxInternalTarget)
                    maxInternalTarget = targetIdx;
            }

            if (branchesOutsideBeforeStart)
                break;

            if (info.Param is not null && referencedParamSet.Add(info.Param))
                referencedParams.Add(info.Param);

            if (info.Local is not null)
            {
                if (referencedLocalSet.Add(info.Local))
                    referencedLocals.Add(info.Local);
                if (info.IsLocalWrite)
                    writtenLocalSet.Add(info.Local);
            }

            if (referencedParams.Count + referencedLocals.Count > MaxOutlinedParameters)
                break;

            if (instructions[k].OpCode.Code != Code.Nop)
            {
                nonNopCount++;
                if (info.IsMeaningfulOp)
                    hasMeaningfulOp = true;
            }
        }

        return found;
    }

    private static OutlineInstructionInfo AnalyzeOutlineInstruction(MethodDef method, Instruction instr)
    {
        var code = instr.OpCode.Code;
        if (IsForbiddenOutlineCode(code))
            return default;

        if (code is Code.Call or Code.Callvirt && instr.Operand is IMethod called)
        {
            if (called.Name == ".ctor" || called.Name == ".cctor")
                return default;
            if (called.MethodSig is not null && (called.MethodSig.CallingConvention & CallingConvention.Mask) == CallingConvention.VarArg)
                return default;
            if (IsStackSensitiveMethod(called))
                return default;

            if (code == Code.Call && called.MethodSig is { HasThis: true })
            {
                var resolved = called as MethodDef ?? called.ResolveMethodDef();
                if (resolved is not null)
                {
                    if (resolved.IsVirtual)
                        return default;
                }
                else if (!IsSameDeclaringType(called.DeclaringType, method.DeclaringType) &&
                         !IsKnownValueType(method, called.DeclaringType))
                {
                    return default;
                }
            }
        }
        else if (code == Code.Newobj && instr.Operand is IMethod newCtor)
        {
            if (newCtor.MethodSig is not null && (newCtor.MethodSig.CallingConvention & CallingConvention.Mask) == CallingConvention.VarArg)
                return default;
            if (IsStackSensitiveMethod(newCtor))
                return default;
        }

        switch (code)
        {
            case Code.Ldarg:
            case Code.Ldarg_S:
            case Code.Ldarg_0:
            case Code.Ldarg_1:
            case Code.Ldarg_2:
            case Code.Ldarg_3:
            {
                var param = instr.Operand as Parameter ?? instr.GetParameter(method.Parameters);
                if (param is null)
                    return default;
                if (param.IsHiddenThisParameter && method.DeclaringType.IsValueType)
                    return default;

                var paramType = param.IsHiddenThisParameter ? method.DeclaringType.ToTypeSig() : param.Type;
                if (!IsEligibleStorageType(paramType, method.DeclaringType))
                    return default;

                return new OutlineInstructionInfo(true, param, null, false, false);
            }

            case Code.Ldloc:
            case Code.Ldloc_S:
            case Code.Ldloc_0:
            case Code.Ldloc_1:
            case Code.Ldloc_2:
            case Code.Ldloc_3:
            {
                var local = instr.Operand as Local ?? instr.GetLocal(method.Body.Variables);
                if (local is null || !IsEligibleStorageType(local.Type, method.DeclaringType))
                    return default;

                return new OutlineInstructionInfo(true, null, local, false, false);
            }

            case Code.Stloc:
            case Code.Stloc_S:
            case Code.Stloc_0:
            case Code.Stloc_1:
            case Code.Stloc_2:
            case Code.Stloc_3:
            {
                var local = instr.Operand as Local ?? instr.GetLocal(method.Body.Variables);
                if (local is null || !IsEligibleStorageType(local.Type, method.DeclaringType))
                    return default;

                return new OutlineInstructionInfo(true, null, local, true, false);
            }

            default:
                return new OutlineInstructionInfo(true, null, null, false, code != Code.Nop);
        }
    }

    private static bool IsForbiddenOutlineCode(Code code) => code is
        Code.Ret or
        Code.Throw or
        Code.Rethrow or
        Code.Endfinally or
        Code.Endfilter or
        Code.Jmp or
        Code.Leave or
        Code.Leave_S or
        Code.Tailcall or
        Code.Arglist or
        Code.Localloc or
        Code.Ldarga or
        Code.Ldarga_S or
        Code.Starg or
        Code.Starg_S or
        Code.Ldloca or
        Code.Ldloca_S or
        Code.Calli or
        Code.Cpblk or
        Code.Initblk or
        Code.Mkrefany or
        Code.Refanyval or
        Code.Refanytype;

    private static bool IsStackSensitiveMethod(IMethod called)
    {
        var declaringFullName = called.DeclaringType?.FullName;
        var methodName = called.Name?.String;

        if (declaringFullName == "System.Reflection.Assembly" &&
            methodName is "GetCallingAssembly" or "GetExecutingAssembly")
        {
            return true;
        }

        if (declaringFullName == "System.Reflection.MethodBase" &&
            methodName == "GetCurrentMethod")
        {
            return true;
        }

        if (declaringFullName == "System.Environment" &&
            methodName == "get_StackTrace")
        {
            return true;
        }

        return declaringFullName is "System.Diagnostics.StackFrame" or "System.Diagnostics.StackTrace";
    }

    private static bool IsSameDeclaringType(ITypeDefOrRef? calledDeclaring, TypeDef? callerDeclaring)
    {
        if (calledDeclaring is null || callerDeclaring is null)
            return false;
        if (ReferenceEquals(calledDeclaring, callerDeclaring))
            return true;

        var resolved = calledDeclaring as TypeDef ?? calledDeclaring.ResolveTypeDef();
        if (resolved is not null)
            return ReferenceEquals(resolved, callerDeclaring);

        return new SigComparer().Equals(calledDeclaring, callerDeclaring);
    }

    private static bool IsKnownValueType(MethodDef caller, ITypeDefOrRef? type)
    {
        if (type is null)
            return false;

        if (type is TypeSpec spec)
        {
            var sig = spec.TypeSig?.RemovePinnedAndModifiers();
            return sig is not null && (sig.IsValueType || sig.ElementType == ElementType.ValueType);
        }

        if (type is TypeDef td)
            return td.IsValueType;

        if (caller.Module?.CorLibTypes.GetCorLibTypeSig(type) is { } corLib)
            return corLib.IsValueType;

        if (type.ResolveTypeDef() is { } resolved)
            return resolved.IsValueType;

        var comparer = new SigComparer();
        foreach (var param in caller.Parameters)
        {
            if (param.Type?.RemovePinnedAndModifiers() is ValueTypeSig vt && comparer.Equals(vt.TypeDefOrRef, type))
                return true;
        }

        if (caller.HasBody)
        {
            foreach (var local in caller.Body.Variables)
            {
                if (local.Type?.RemovePinnedAndModifiers() is ValueTypeSig vt && comparer.Equals(vt.TypeDefOrRef, type))
                    return true;
            }
        }

        return false;
    }

    private static bool IsEligibleStorageType(TypeSig? sig, TypeDef declaringType)
    {
        if (sig is null)
            return false;

        while (sig is ModifierSig mod)
            sig = mod.Next;

        if (sig is null or PinnedSig or ByRefSig or PtrSig or FnPtrSig or GenericVar or GenericMVar)
            return false;

        if (sig.ElementType is ElementType.Void or ElementType.TypedByRef or ElementType.ByRef
            or ElementType.Ptr or ElementType.FnPtr or ElementType.Var or ElementType.MVar or ElementType.Pinned)
            return false;

        if (sig is SZArraySig sz)
            return IsEligibleStorageType(sz.Next, declaringType);

        if (sig is ArraySig arr)
            return IsEligibleStorageType(arr.Next, declaringType);

        if (sig is GenericInstSig gen)
        {
            if (!IsEligibleStorageType(gen.GenericType, declaringType))
                return false;
            foreach (var arg in gen.GenericArguments)
            {
                if (!IsEligibleStorageType(arg, declaringType))
                    return false;
            }

            return true;
        }

        if (sig is TypeDefOrRefSig tdor)
        {
            var typeRef = tdor.TypeDefOrRef;
            if (typeRef is null)
                return false;

            var fullName = typeRef.FullName;
            if (IsKnownRefLikeTypeName(fullName))
                return false;

            if (declaringType.Module?.CorLibTypes.GetCorLibTypeSig(typeRef) is not null)
                return true;

            var resolved = typeRef as TypeDef ?? typeRef.ResolveTypeDef();
            if (resolved is not null)
                return !IsRefLikeTypeDef(resolved);

            if (IsKnownSafeUnresolvedType(fullName))
                return true;

            var simpleName = StripGenericArity(typeRef.Name?.String);
            if (simpleName is not null &&
                (simpleName.EndsWith("Span", StringComparison.Ordinal) ||
                 simpleName.EndsWith("Handler", StringComparison.Ordinal) ||
                 simpleName.EndsWith("Reader", StringComparison.Ordinal) ||
                 simpleName.EndsWith("Writer", StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKnownRefLikeTypeName(string fullName) => fullName is
        "System.Span`1" or
        "System.ReadOnlySpan`1" or
        "System.TypedReference" or
        "System.ArgIterator" or
        "System.RuntimeArgumentHandle" or
        "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler" or
        "System.Text.Json.Utf8JsonReader" or
        "System.Buffers.SequenceReader`1";

    private static bool IsKnownSafeUnresolvedType(string fullName) => fullName is
        "System.Collections.Generic.List`1" or
        "System.Collections.Generic.Dictionary`2" or
        "System.Collections.Generic.HashSet`1" or
        "System.Collections.Generic.Queue`1" or
        "System.Collections.Generic.Stack`1" or
        "System.Text.StringBuilder" or
        "System.DateTime" or
        "System.DateTimeOffset" or
        "System.TimeSpan" or
        "System.Guid" or
        "System.Decimal" or
        "System.Type" or
        "System.Exception" or
        "System.Threading.CancellationToken" or
        "System.Threading.Tasks.Task" or
        "System.Threading.Tasks.Task`1" or
        "System.Threading.Tasks.ValueTask" or
        "System.Threading.Tasks.ValueTask`1" or
        "System.Nullable`1";

    private static string? StripGenericArity(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return name;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static bool IsRefLikeTypeDef(TypeDef type) =>
        type.HasCustomAttributes &&
        type.CustomAttributes.Any(static a => a.TypeFullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute");

    private static bool IsInt32Type(TypeSig? sig) =>
        sig?.RemovePinnedAndModifiers()?.ElementType == ElementType.I4;

    private static int GenerateNonZeroInt32()
    {
        Span<byte> buf = stackalloc byte[4];
        int value;
        do
        {
            ObfyRandom.Fill(buf);
            value = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buf);
        }
        while (value == 0);
        return value;
    }

    private static MethodDef OutlineSliceIntoHelper(
        ModuleDef module,
        MethodDef caller,
        OutlineSlice slice,
        string helperName)
    {
        var paramSigs = new List<TypeSig>(
            slice.ReadOnlyParams.Count + slice.ReadOnlyLocals.Count + slice.WrittenLocals.Count);

        var roParamKeys = new int?[slice.ReadOnlyParams.Count];
        for (var i = 0; i < slice.ReadOnlyParams.Count; i++)
        {
            var p = slice.ReadOnlyParams[i];
            var pType = p.IsHiddenThisParameter ? caller.DeclaringType.ToTypeSig() : p.Type;
            paramSigs.Add(pType);
            if (IsInt32Type(pType))
                roParamKeys[i] = GenerateNonZeroInt32();
        }

        var roLocalKeys = new int?[slice.ReadOnlyLocals.Count];
        for (var i = 0; i < slice.ReadOnlyLocals.Count; i++)
        {
            var loc = slice.ReadOnlyLocals[i];
            paramSigs.Add(loc.Type);
            if (IsInt32Type(loc.Type))
                roLocalKeys[i] = GenerateNonZeroInt32();
        }

        for (var i = 0; i < slice.WrittenLocals.Count; i++)
            paramSigs.Add(new ByRefSig(slice.WrittenLocals[i].Type));

        var helper = new MethodDefUser(
            helperName,
            MethodSig.CreateStatic(module.CorLibTypes.Void, paramSigs.ToArray()),
            MethodImplAttributes.IL | MethodImplAttributes.NoInlining,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);

        var helperBody = new CilBody
        {
            InitLocals = true,
            KeepOldMaxStack = false
        };
        helper.Body = helperBody;

        var paramMap = new Dictionary<Parameter, Parameter>(slice.ReadOnlyParams.Count);
        var roLocalParamMap = new Dictionary<Local, Parameter>(slice.ReadOnlyLocals.Count);
        var writtenLocalMappings = new List<(Local CallerLocal, Parameter ByRefParam, Local HelperLocal)>(slice.WrittenLocals.Count);
        var writtenLocalMap = new Dictionary<Local, Local>(slice.WrittenLocals.Count);

        var idx = 0;
        for (var i = 0; i < slice.ReadOnlyParams.Count; i++, idx++)
        {
            var hp = helper.Parameters[idx];
            paramMap[slice.ReadOnlyParams[i]] = hp;
            if (roParamKeys[i] is { } key)
                EmitXorDecodeParameter(helperBody, hp, key);
        }

        for (var i = 0; i < slice.ReadOnlyLocals.Count; i++, idx++)
        {
            var hp = helper.Parameters[idx];
            roLocalParamMap[slice.ReadOnlyLocals[i]] = hp;
            if (roLocalKeys[i] is { } key)
                EmitXorDecodeParameter(helperBody, hp, key);
        }

        for (var i = 0; i < slice.WrittenLocals.Count; i++, idx++)
        {
            var callerLocal = slice.WrittenLocals[i];
            var byRefParam = helper.Parameters[idx];
            var helperLocal = new Local(callerLocal.Type);
            helperBody.Variables.Add(helperLocal);
            writtenLocalMappings.Add((callerLocal, byRefParam, helperLocal));
            writtenLocalMap[callerLocal] = helperLocal;

            helperBody.Instructions.Add(CreateLoadParameter(byRefParam));
            helperBody.Instructions.Add(CreateLoadIndirect(callerLocal.Type));
            helperBody.Instructions.Add(Instruction.Create(OpCodes.Stloc, helperLocal));
        }

        var callerInstructions = caller.Body.Instructions;
        var origToClone = new Dictionary<Instruction, Instruction>(slice.End - slice.Start);
        var branchFixups = new List<(Instruction Clone, Instruction OrigTarget)>();
        var switchFixups = new List<(Instruction Clone, IList<Instruction> OrigTargets)>();

        for (var k = slice.Start; k < slice.End; k++)
        {
            var orig = callerInstructions[k];
            Instruction clone;
            switch (orig.OpCode.Code)
            {
                case Code.Ldarg:
                case Code.Ldarg_S:
                case Code.Ldarg_0:
                case Code.Ldarg_1:
                case Code.Ldarg_2:
                case Code.Ldarg_3:
                {
                    var callerParam = orig.Operand as Parameter ?? orig.GetParameter(caller.Parameters);
                    clone = CreateLoadParameter(paramMap[callerParam!]);
                    break;
                }

                case Code.Ldloc:
                case Code.Ldloc_S:
                case Code.Ldloc_0:
                case Code.Ldloc_1:
                case Code.Ldloc_2:
                case Code.Ldloc_3:
                {
                    var callerLocal = orig.Operand as Local ?? orig.GetLocal(caller.Body.Variables);
                    clone = writtenLocalMap.TryGetValue(callerLocal!, out var helperLocal)
                        ? Instruction.Create(OpCodes.Ldloc, helperLocal)
                        : CreateLoadParameter(roLocalParamMap[callerLocal!]);
                    break;
                }

                case Code.Stloc:
                case Code.Stloc_S:
                case Code.Stloc_0:
                case Code.Stloc_1:
                case Code.Stloc_2:
                case Code.Stloc_3:
                {
                    var callerLocal = orig.Operand as Local ?? orig.GetLocal(caller.Body.Variables);
                    clone = Instruction.Create(OpCodes.Stloc, writtenLocalMap[callerLocal!]);
                    break;
                }

                default:
                    if (orig.Operand is Instruction target)
                    {
                        clone = new Instruction(orig.OpCode, null);
                        branchFixups.Add((clone, target));
                    }
                    else if (orig.Operand is IList<Instruction> targets)
                    {
                        clone = new Instruction(orig.OpCode, null);
                        switchFixups.Add((clone, targets));
                    }
                    else
                    {
                        clone = new Instruction(orig.OpCode, orig.Operand);
                    }
                    break;
            }

            origToClone[orig] = clone;
            helperBody.Instructions.Add(clone);
        }

        foreach (var (clone, origTarget) in branchFixups)
            clone.Operand = origToClone[origTarget];

        foreach (var (clone, origTargets) in switchFixups)
        {
            var remapped = new Instruction[origTargets.Count];
            for (var t = 0; t < origTargets.Count; t++)
                remapped[t] = origToClone[origTargets[t]];
            clone.Operand = remapped;
        }

        foreach (var (callerLocal, byRefParam, helperLocal) in writtenLocalMappings)
        {
            helperBody.Instructions.Add(CreateLoadParameter(byRefParam));
            helperBody.Instructions.Add(Instruction.Create(OpCodes.Ldloc, helperLocal));
            helperBody.Instructions.Add(CreateStoreIndirect(callerLocal.Type));
        }

        helperBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        helperBody.SimplifyBranches();
        helperBody.OptimizeBranches();
        helperBody.UpdateInstructionOffsets();

        // Build call-site trampoline in caller and mutate instructions[slice.Start] in-place.
        var trampoline = new List<Instruction>(
            slice.ReadOnlyParams.Count * 3 + slice.ReadOnlyLocals.Count * 3 + slice.WrittenLocals.Count + 1);

        for (var i = 0; i < slice.ReadOnlyParams.Count; i++)
        {
            trampoline.Add(CreateLoadParameter(slice.ReadOnlyParams[i]));
            if (roParamKeys[i] is { } key)
            {
                trampoline.Add(Instruction.CreateLdcI4(key));
                trampoline.Add(Instruction.Create(OpCodes.Xor));
            }
        }

        for (var i = 0; i < slice.ReadOnlyLocals.Count; i++)
        {
            trampoline.Add(Instruction.Create(OpCodes.Ldloc, slice.ReadOnlyLocals[i]));
            if (roLocalKeys[i] is { } key)
            {
                trampoline.Add(Instruction.CreateLdcI4(key));
                trampoline.Add(Instruction.Create(OpCodes.Xor));
            }
        }

        for (var i = 0; i < slice.WrittenLocals.Count; i++)
            trampoline.Add(Instruction.Create(OpCodes.Ldloca, slice.WrittenLocals[i]));

        trampoline.Add(Instruction.Create(OpCodes.Call, helper));

        var entryInstr = callerInstructions[slice.Start];
        entryInstr.OpCode = trampoline[0].OpCode;
        entryInstr.Operand = trampoline[0].Operand;

        var removeCount = slice.End - slice.Start - 1;
        for (var r = 0; r < removeCount; r++)
            callerInstructions.RemoveAt(slice.Start + 1);

        for (var t = 1; t < trampoline.Count; t++)
            callerInstructions.Insert(slice.Start + t, trampoline[t]);

        return helper;
    }

    private static void EmitXorDecodeParameter(CilBody body, Parameter param, int key)
    {
        body.Instructions.Add(CreateLoadParameter(param));
        body.Instructions.Add(Instruction.CreateLdcI4(key));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(CreateStoreParameter(param));
    }

    private static Instruction CreateLoadIndirect(TypeSig typeSig)
    {
        var unwrapped = typeSig.RemovePinnedAndModifiers();
        return unwrapped?.ElementType switch
        {
            ElementType.Boolean or ElementType.U1 => Instruction.Create(OpCodes.Ldind_U1),
            ElementType.I1 => Instruction.Create(OpCodes.Ldind_I1),
            ElementType.I2 => Instruction.Create(OpCodes.Ldind_I2),
            ElementType.U2 or ElementType.Char => Instruction.Create(OpCodes.Ldind_U2),
            ElementType.I4 => Instruction.Create(OpCodes.Ldind_I4),
            ElementType.U4 => Instruction.Create(OpCodes.Ldind_U4),
            ElementType.I8 or ElementType.U8 => Instruction.Create(OpCodes.Ldind_I8),
            ElementType.R4 => Instruction.Create(OpCodes.Ldind_R4),
            ElementType.R8 => Instruction.Create(OpCodes.Ldind_R8),
            ElementType.I or ElementType.U => Instruction.Create(OpCodes.Ldind_I),
            ElementType.String or ElementType.Object or ElementType.Class or ElementType.SZArray or ElementType.Array
                => Instruction.Create(OpCodes.Ldind_Ref),
            ElementType.GenericInst when !unwrapped.IsValueType
                => Instruction.Create(OpCodes.Ldind_Ref),
            _ => Instruction.Create(OpCodes.Ldobj, (unwrapped ?? typeSig).ToTypeDefOrRef())
        };
    }

    private static Instruction CreateStoreIndirect(TypeSig typeSig)
    {
        var unwrapped = typeSig.RemovePinnedAndModifiers();
        return unwrapped?.ElementType switch
        {
            ElementType.Boolean or ElementType.I1 or ElementType.U1 => Instruction.Create(OpCodes.Stind_I1),
            ElementType.I2 or ElementType.U2 or ElementType.Char => Instruction.Create(OpCodes.Stind_I2),
            ElementType.I4 or ElementType.U4 => Instruction.Create(OpCodes.Stind_I4),
            ElementType.I8 or ElementType.U8 => Instruction.Create(OpCodes.Stind_I8),
            ElementType.R4 => Instruction.Create(OpCodes.Stind_R4),
            ElementType.R8 => Instruction.Create(OpCodes.Stind_R8),
            ElementType.I or ElementType.U => Instruction.Create(OpCodes.Stind_I),
            ElementType.String or ElementType.Object or ElementType.Class or ElementType.SZArray or ElementType.Array
                => Instruction.Create(OpCodes.Stind_Ref),
            ElementType.GenericInst when !unwrapped.IsValueType
                => Instruction.Create(OpCodes.Stind_Ref),
            _ => Instruction.Create(OpCodes.Stobj, (unwrapped ?? typeSig).ToTypeDefOrRef())
        };
    }

    #endregion
}
