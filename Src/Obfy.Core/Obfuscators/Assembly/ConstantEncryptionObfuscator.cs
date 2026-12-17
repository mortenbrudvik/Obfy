using System.Buffers.Binary;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Encrypts numeric constants (int, long, float, double) in .NET assemblies.
/// </summary>
public class ConstantEncryptionObfuscator : IObfuscator
{
    private readonly ILogger<ConstantEncryptionObfuscator> _logger;

    public ConstantEncryptionObfuscator(ILogger<ConstantEncryptionObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "ConstantEncryption";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.ConstantEncryption;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.ConstantEncryption.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.ConstantEncryption;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting constant encryption with algorithm {Algorithm}", settings.Algorithm);

        try
        {
            // Generate encryption key and per-build index/salt masks for this assembly
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);
            var indexXor = GenerateNonZeroInt32();
            var saltSeed = GenerateNonZeroInt32();

            // Store encrypted constants
            var encryptedConstants = new List<byte[]>();
            var mbaSplitCounter = RandomNumberGenerator.GetInt32(2);
            MemberRefUser? tickCountMethod = null;
            if (settings.EnableMbaExpressions)
            {
                var envType = FrameworkReferences.Type(module, "System", "Environment");
                tickCountMethod = new MemberRefUser(
                    module,
                    "get_TickCount",
                    MethodSig.CreateStatic(module.CorLibTypes.Int32),
                    envType);
            }

            // Build decryptor type with methods for each constant type; defer .cctor key emission
            // and adding to module until at least one constant is encrypted so 0-item runs leave no dead decryptor.
            var decryptorType = CreateDecryptorType(
                module, settings.Algorithm, saltSeed, out var keyField, out var indexXorField);
            var decryptInt32 = decryptorType.FindMethod("DecryptInt32")
                ?? throw new InvalidOperationException("Constant decryptor DecryptInt32 missing.");
            var decryptInt64 = decryptorType.FindMethod("DecryptInt64")
                ?? throw new InvalidOperationException("Constant decryptor DecryptInt64 missing.");
            var decryptSingle = decryptorType.FindMethod("DecryptSingle")
                ?? throw new InvalidOperationException("Constant decryptor DecryptSingle missing.");
            var decryptDouble = decryptorType.FindMethod("DecryptDouble")
                ?? throw new InvalidOperationException("Constant decryptor DecryptDouble missing.");

            var skipVirtualized = VirtualizationObfuscator.IsActive(context.Settings)
                ? VirtualizationObfuscator.SelectSet(context)
                : null;
            var skippedForVm = skipVirtualized is { Count: > 0 } ? new HashSet<MethodDef>() : null;

            foreach (var type in module.GetTypes())
            {
                if (RuntimeInjection.IsInjectedHelper(context, type))
                    continue;
                if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.Constants, context.Warnings))
                    continue;

                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.Constants, context.Warnings))
                        continue;

                    if (skipVirtualized is not null && skipVirtualized.Contains(method))
                    {
                        skippedForVm?.Add(method);
                        continue;
                    }

                    stats.ConstantsEncrypted += EncryptMethodConstants(
                        method,
                        key,
                        settings,
                        indexXor,
                        saltSeed,
                        encryptedConstants,
                        decryptInt32,
                        decryptInt64,
                        decryptSingle,
                        decryptDouble,
                        tickCountMethod,
                        ref mbaSplitCounter,
                        context,
                        cancellationToken);
                }
            }

            var cctorPrefixCount = 0;
            var cctorPrefixLocalCount = 0;

            if (encryptedConstants.Count > 0)
            {
                var bridgeSecret = context.IntegrityBridgeSecret;
                var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
                var cctor = InitializeDecryptorCctor(
                    module, decryptorType, keyField, indexXorField, embeddedKey, indexXor,
                    out cctorPrefixCount, out cctorPrefixLocalCount);
                if (bridgeSecret is { Length: 32 })
                    context.IntegrityBoundKeyFields.Add((cctor, keyField));

                RuntimeInjection.AddType(context, decryptorType);
                StoreEncryptedConstants(module, decryptorType, encryptedConstants, cctorPrefixCount, cctorPrefixLocalCount);
            }
            else if (skippedForVm is { Count: > 0 })
            {
                // Fallback only runs at P24 (after AntiTamper P22), so keep realKey unmasked.
                InitializeDecryptorCctor(
                    module, decryptorType, keyField, indexXorField, key, indexXor,
                    out cctorPrefixCount, out cctorPrefixLocalCount);
            }

            if (skippedForVm is { Count: > 0 })
            {
                context.ConstantEncryptionFallback = new PendingFallback(
                    module,
                    context,
                    decryptorType,
                    keyField,
                    key,
                    settings,
                    indexXor,
                    saltSeed,
                    encryptedConstants,
                    decryptInt32,
                    decryptInt64,
                    decryptSingle,
                    decryptDouble,
                    tickCountMethod,
                    mbaSplitCounter,
                    cctorPrefixCount,
                    cctorPrefixLocalCount,
                    skippedForVm);
            }

            _logger.LogInformation("Encrypted {Count} constants", stats.ConstantsEncrypted);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Constant encryption failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Constant encryption failed: {ex.Message}", ex));
        }
    }

    private static int GenerateNonZeroInt32()
    {
        int value;
        do
        {
            value = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        }
        while (value == 0);
        return value;
    }

    private static int EncryptMethodConstants(
        MethodDef method,
        byte[] key,
        ConstantEncryptionSettings settings,
        int indexXor,
        int saltSeed,
        List<byte[]> encryptedConstants,
        MethodDef decryptInt32,
        MethodDef decryptInt64,
        MethodDef decryptSingle,
        MethodDef decryptDouble,
        MemberRefUser? tickCountMethod,
        ref int mbaSplitCounter,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        var encryptedCount = 0;
        var mbaApplied = false;
        Local? tmpA = null;
        Local? tmpB = null;
        HashSet<Instruction>? mbaBinaryInstructions = null;

        if (settings.EnableMbaExpressions)
        {
            var binaryMbaCount = ApplyBinaryMbaExpressions(
                method,
                ref tmpA,
                ref tmpB,
                out mbaBinaryInstructions,
                cancellationToken);
            if (binaryMbaCount > 0)
            {
                encryptedCount += binaryMbaCount;
                mbaApplied = true;
            }
        }

        for (var i = 0; i < instructions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var instr = instructions[i];
            if (mbaBinaryInstructions is not null && mbaBinaryInstructions.Contains(instr))
                continue;

            if (settings.EncryptIntegers || settings.EnableMbaExpressions)
            {
                if (IsStringDecryptorIndexLoad(instructions, i, context))
                    continue;

                var intValue = ExtractInt32Value(instr);
                if (intValue.HasValue && !ShouldSkipInt32(intValue.Value, settings))
                {
                    var useMba = settings.EnableMbaExpressions &&
                                 tickCountMethod is not null &&
                                 (!settings.EncryptIntegers || (mbaSplitCounter++ & 1) == 0);
                    if (useMba)
                    {
                        tmpA ??= AddInt32Local(method);
                        EmitMbaConstant(instructions, ref i, intValue.Value, tickCountMethod!, tmpA, ref encryptedCount);
                        mbaApplied = true;
                        continue;
                    }

                    if (settings.EncryptIntegers)
                    {
                        EmitEncryptedConstant(
                            instructions, ref i, BitConverter.GetBytes(intValue.Value), key, settings.Algorithm,
                            indexXor, saltSeed, encryptedConstants, decryptInt32, ref encryptedCount);
                        continue;
                    }
                }
            }

            if (settings.EncryptLongs)
            {
                var longValue = ExtractInt64Value(instr);
                if (longValue.HasValue && !ShouldSkipInt64(longValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(longValue.Value), key, settings.Algorithm,
                        indexXor, saltSeed, encryptedConstants, decryptInt64, ref encryptedCount);
                    continue;
                }
            }

            if (settings.EncryptFloats)
            {
                var floatValue = ExtractSingleValue(instr);
                if (floatValue.HasValue && !ShouldSkipSingle(floatValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(floatValue.Value), key, settings.Algorithm,
                        indexXor, saltSeed, encryptedConstants, decryptSingle, ref encryptedCount);
                    continue;
                }
            }

            if (settings.EncryptDoubles)
            {
                var doubleValue = ExtractDoubleValue(instr);
                if (doubleValue.HasValue && !ShouldSkipDouble(doubleValue.Value, settings))
                {
                    EmitEncryptedConstant(
                        instructions, ref i, BitConverter.GetBytes(doubleValue.Value), key, settings.Algorithm,
                        indexXor, saltSeed, encryptedConstants, decryptDouble, ref encryptedCount);
                    continue;
                }
            }
        }

        // Fix branch targets and instruction offsets after modifications
        if (encryptedCount > 0)
        {
            body.SimplifyBranches();
            body.OptimizeBranches();

            if (mbaApplied)
                body.KeepOldMaxStack = false;

            if (body.InitLocals == false && body.Variables.Count > 0)
                body.InitLocals = true;

            body.UpdateInstructionOffsets();
        }

        return encryptedCount;
    }

    private static Local AddInt32Local(MethodDef method)
    {
        var local = new Local(method.Module.CorLibTypes.Int32);
        method.Body.Variables.Add(local);
        return local;
    }

    private static void EmitMbaConstant(
        IList<Instruction> instructions,
        ref int instructionIndex,
        int value,
        MemberRefUser tickCountMethod,
        Local tmpA,
        ref int encryptedCount)
    {
        int k1;
        do
        {
            k1 = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        }
        while (k1 == 0 || k1 == value);

        var k2 = unchecked(value - k1);

        // Encode value as (x ^ k2) + ((x & k2) << 1) where x = k1 ^ ((TickCount * (TickCount + 1)) & 1).
        // Mutating the original instruction in-place preserves any branch targets landing on it.
        ObfuscatorHelpers.SetLdcI4(instructions[instructionIndex], k1);

        var tail = new Instruction[]
        {
            Instruction.Create(OpCodes.Call, tickCountMethod),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Mul),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Xor),
            Instruction.Create(OpCodes.Stloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.CreateLdcI4(k2),
            Instruction.Create(OpCodes.Xor),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.CreateLdcI4(k2),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Shl),
            Instruction.Create(OpCodes.Add)
        };

        for (var j = 0; j < tail.Length; j++)
            instructions.Insert(instructionIndex + 1 + j, tail[j]);

        instructionIndex += tail.Length;
        encryptedCount++;
    }

    private static int ApplyBinaryMbaExpressions(
        MethodDef method,
        ref Local? tmpA,
        ref Local? tmpB,
        out HashSet<Instruction>? syntheticInstructions,
        CancellationToken cancellationToken)
    {
        syntheticInstructions = null;
        var body = method.Body;
        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return 0;

        var stateBefore = AnalyzeStackTypes(method);
        if (stateBefore is null)
            return 0;

        List<(int Index, Code OpCode)>? targets = null;
        for (var i = 0; i < instructions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var code = instructions[i].OpCode.Code;
            if (code is not (Code.Add or Code.Sub or Code.Xor or Code.And or Code.Or))
                continue;

            if (i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1]))
                continue;

            var stack = stateBefore[i];
            if (stack is null || stack.Length < 2)
                continue;

            if (stack[^1] == StackSlotType.Int32 && stack[^2] == StackSlotType.Int32)
            {
                targets ??= new List<(int, Code)>();
                targets.Add((i, code));
            }
        }

        if (targets is null || targets.Count == 0)
            return 0;

        tmpA ??= AddInt32Local(method);
        tmpB ??= AddInt32Local(method);
        syntheticInstructions = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);

        // Rewrite in reverse order so earlier indices stay valid and branch targets on the original instruction are kept.
        for (var t = targets.Count - 1; t >= 0; t--)
        {
            var (idx, opCode) = targets[t];
            var instr = instructions[idx];

            instr.OpCode = OpCodes.Stloc;
            instr.Operand = tmpB;
            syntheticInstructions.Add(instr);

            var seq = BuildBinaryMbaSequence(opCode, tmpA, tmpB);
            for (var j = 0; j < seq.Length; j++)
            {
                instructions.Insert(idx + 1 + j, seq[j]);
                syntheticInstructions.Add(seq[j]);
            }
        }

        return targets.Count;
    }

    private static Instruction[] BuildBinaryMbaSequence(Code opCode, Local tmpA, Local tmpB) => opCode switch
    {
        // x + y -> (x ^ y) + ((x & y) << 1)
        Code.Add =>
        [
            Instruction.Create(OpCodes.Stloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.Xor),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Shl),
            Instruction.Create(OpCodes.Add)
        ],
        // x - y -> (x ^ ~y) + ((x & ~y) << 1) + 1
        Code.Sub =>
        [
            Instruction.Create(OpCodes.Stloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.Not),
            Instruction.Create(OpCodes.Xor),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.Not),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Shl),
            Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Add)
        ],
        // x ^ y -> (x | y) - (x & y)
        Code.Xor =>
        [
            Instruction.Create(OpCodes.Stloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.Or),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Sub)
        ],
        // x | y -> (x ^ y) + (x & y)
        Code.Or =>
        [
            Instruction.Create(OpCodes.Stloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.Xor),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Add)
        ],
        // x & y -> (x + y) - (x | y)
        Code.And =>
        [
            Instruction.Create(OpCodes.Stloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Ldloc, tmpA),
            Instruction.Create(OpCodes.Ldloc, tmpB),
            Instruction.Create(OpCodes.Or),
            Instruction.Create(OpCodes.Sub)
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(opCode), opCode, "Unsupported MBA binary opcode.")
    };

    internal enum StackSlotType : byte
    {
        Unknown = 0,
        Int32 = 1,
        Int64 = 2,
        NativeInt = 3,
        Float = 4,
        ByRef = 5,
        ObjRef = 6,
        Other = 7
    }

    internal static StackSlotType[]?[]? AnalyzeStackTypes(MethodDef method)
    {
        var body = method.Body;
        if (body is null)
            return null;

        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return Array.Empty<StackSlotType[]?>();

        var indexOf = new Dictionary<Instruction, int>(instructions.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < instructions.Count; i++)
            indexOf[instructions[i]] = i;

        var stateBefore = new StackSlotType[instructions.Count][];
        var worklist = new Queue<int>();

        bool MergeAndEnqueue(int targetIndex, StackSlotType[] incoming)
        {
            if (targetIndex < 0 || targetIndex >= instructions.Count)
                return false;

            var existing = stateBefore[targetIndex];
            if (existing is null)
            {
                stateBefore[targetIndex] = incoming.Length == 0
                    ? Array.Empty<StackSlotType>()
                    : (StackSlotType[])incoming.Clone();
                worklist.Enqueue(targetIndex);
                return true;
            }

            if (existing.Length != incoming.Length)
                return false;

            var changed = false;
            for (var k = 0; k < existing.Length; k++)
            {
                if (existing[k] != incoming[k] && existing[k] != StackSlotType.Unknown)
                {
                    existing[k] = StackSlotType.Unknown;
                    changed = true;
                }
            }

            if (changed)
                worklist.Enqueue(targetIndex);

            return true;
        }

        if (!MergeAndEnqueue(0, Array.Empty<StackSlotType>()))
            return null;

        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                if (eh.TryStart is not null && eh.TryStart != eh.TryEnd)
                {
                    if (!indexOf.TryGetValue(eh.TryStart, out var tryIdx) ||
                        !MergeAndEnqueue(tryIdx, Array.Empty<StackSlotType>()))
                    {
                        return null;
                    }
                }

                if (eh.FilterStart is not null)
                {
                    if (!indexOf.TryGetValue(eh.FilterStart, out var filterIdx) ||
                        !MergeAndEnqueue(filterIdx, [StackSlotType.ObjRef]))
                    {
                        return null;
                    }
                }

                if (eh.HandlerStart is not null && eh.HandlerStart != eh.HandlerEnd)
                {
                    if (!indexOf.TryGetValue(eh.HandlerStart, out var handlerIdx))
                        return null;

                    var handlerEntry = eh.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter
                        ? new[] { StackSlotType.ObjRef }
                        : Array.Empty<StackSlotType>();
                    if (!MergeAndEnqueue(handlerIdx, handlerEntry))
                        return null;
                }
            }
        }

        var hasReturnValue = method.ReturnType?.RemovePinnedAndModifiers()?.ElementType is { } retType &&
                             retType != ElementType.Void;

        while (worklist.Count > 0)
        {
            var idx = worklist.Dequeue();
            var instr = instructions[idx];
            var current = stateBefore[idx]!;

            if (!TryStepStack(method, body, instr, hasReturnValue, current, out var nextStack))
                return null;

            switch (instr.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                    if (instr.Operand is not Instruction branchTarget ||
                        !indexOf.TryGetValue(branchTarget, out var branchIdx) ||
                        !MergeAndEnqueue(branchIdx, nextStack))
                    {
                        return null;
                    }
                    break;

                case FlowControl.Cond_Branch:
                    if (idx + 1 < instructions.Count && !MergeAndEnqueue(idx + 1, nextStack))
                        return null;

                    if (instr.Operand is Instruction condTarget)
                    {
                        if (!indexOf.TryGetValue(condTarget, out var condIdx) || !MergeAndEnqueue(condIdx, nextStack))
                            return null;
                    }
                    else if (instr.Operand is IList<Instruction> switchTargets)
                    {
                        foreach (var target in switchTargets)
                        {
                            if (target is null ||
                                !indexOf.TryGetValue(target, out var switchIdx) ||
                                !MergeAndEnqueue(switchIdx, nextStack))
                            {
                                return null;
                            }
                        }
                    }
                    else
                    {
                        return null;
                    }
                    break;

                case FlowControl.Return:
                case FlowControl.Throw:
                    break;

                case FlowControl.Call:
                    if (instr.OpCode.Code != Code.Jmp &&
                        idx + 1 < instructions.Count &&
                        !MergeAndEnqueue(idx + 1, nextStack))
                    {
                        return null;
                    }
                    break;

                default:
                    if (idx + 1 < instructions.Count && !MergeAndEnqueue(idx + 1, nextStack))
                        return null;
                    break;
            }
        }

        return stateBefore;
    }

    private static bool TryStepStack(
        MethodDef method,
        CilBody body,
        Instruction instr,
        bool hasReturnValue,
        StackSlotType[] current,
        out StackSlotType[] next)
    {
        instr.CalculateStackUsage(hasReturnValue, out var pushes, out var pops);
        if (pops < 0)
        {
            next = pushes == 0 ? Array.Empty<StackSlotType>() : MakeFilled(pushes, StackSlotType.Unknown);
            return true;
        }

        if (pops > current.Length)
        {
            next = Array.Empty<StackSlotType>();
            return false;
        }

        var remaining = current.Length - pops;
        if (pushes == 0)
        {
            next = remaining == 0 ? Array.Empty<StackSlotType>() : current[..remaining];
            return true;
        }

        var code = instr.OpCode.Code;
        if (code == Code.Dup)
        {
            if (current.Length < 1)
            {
                next = Array.Empty<StackSlotType>();
                return false;
            }

            next = new StackSlotType[current.Length + 1];
            Array.Copy(current, 0, next, 0, current.Length);
            next[current.Length] = current[^1];
            return true;
        }

        next = new StackSlotType[remaining + pushes];
        if (remaining > 0)
            Array.Copy(current, 0, next, 0, remaining);

        if (pushes == 1)
        {
            next[remaining] = ClassifyPushedType(method, body, instr, current);
        }
        else
        {
            for (var k = 0; k < pushes; k++)
                next[remaining + k] = StackSlotType.Unknown;
        }

        return true;
    }

    private static StackSlotType[] MakeFilled(int count, StackSlotType value)
    {
        var arr = new StackSlotType[count];
        Array.Fill(arr, value);
        return arr;
    }

    private static StackSlotType ClassifyPushedType(
        MethodDef method,
        CilBody body,
        Instruction instr,
        StackSlotType[] stackBefore)
    {
        switch (instr.OpCode.Code)
        {
            case Code.Ldc_I4:
            case Code.Ldc_I4_S:
            case Code.Ldc_I4_M1:
            case Code.Ldc_I4_0:
            case Code.Ldc_I4_1:
            case Code.Ldc_I4_2:
            case Code.Ldc_I4_3:
            case Code.Ldc_I4_4:
            case Code.Ldc_I4_5:
            case Code.Ldc_I4_6:
            case Code.Ldc_I4_7:
            case Code.Ldc_I4_8:
            case Code.Sizeof:
            case Code.Ldind_I1:
            case Code.Ldind_U1:
            case Code.Ldind_I2:
            case Code.Ldind_U2:
            case Code.Ldind_I4:
            case Code.Ldind_U4:
            case Code.Ldelem_I1:
            case Code.Ldelem_U1:
            case Code.Ldelem_I2:
            case Code.Ldelem_U2:
            case Code.Ldelem_I4:
            case Code.Ldelem_U4:
            case Code.Conv_I1:
            case Code.Conv_U1:
            case Code.Conv_I2:
            case Code.Conv_U2:
            case Code.Conv_I4:
            case Code.Conv_U4:
            case Code.Conv_Ovf_I1:
            case Code.Conv_Ovf_U1:
            case Code.Conv_Ovf_I2:
            case Code.Conv_Ovf_U2:
            case Code.Conv_Ovf_I4:
            case Code.Conv_Ovf_U4:
            case Code.Conv_Ovf_I1_Un:
            case Code.Conv_Ovf_U1_Un:
            case Code.Conv_Ovf_I2_Un:
            case Code.Conv_Ovf_U2_Un:
            case Code.Conv_Ovf_I4_Un:
            case Code.Conv_Ovf_U4_Un:
            case Code.Ceq:
            case Code.Cgt:
            case Code.Cgt_Un:
            case Code.Clt:
            case Code.Clt_Un:
                return StackSlotType.Int32;

            case Code.Ldc_I8:
            case Code.Ldind_I8:
            case Code.Ldelem_I8:
            case Code.Conv_I8:
            case Code.Conv_U8:
            case Code.Conv_Ovf_I8:
            case Code.Conv_Ovf_U8:
            case Code.Conv_Ovf_I8_Un:
            case Code.Conv_Ovf_U8_Un:
                return StackSlotType.Int64;

            case Code.Ldftn:
            case Code.Ldvirtftn:
            case Code.Localloc:
            case Code.Ldlen:
            case Code.Ldind_I:
            case Code.Ldelem_I:
            case Code.Conv_I:
            case Code.Conv_U:
            case Code.Conv_Ovf_I:
            case Code.Conv_Ovf_U:
            case Code.Conv_Ovf_I_Un:
            case Code.Conv_Ovf_U_Un:
                return StackSlotType.NativeInt;

            case Code.Ldc_R4:
            case Code.Ldc_R8:
            case Code.Ldind_R4:
            case Code.Ldind_R8:
            case Code.Ldelem_R4:
            case Code.Ldelem_R8:
            case Code.Conv_R4:
            case Code.Conv_R8:
            case Code.Conv_R_Un:
            case Code.Ckfinite:
                return StackSlotType.Float;

            case Code.Ldstr:
            case Code.Ldnull:
            case Code.Newarr:
            case Code.Box:
            case Code.Castclass:
            case Code.Isinst:
            case Code.Ldind_Ref:
            case Code.Ldelem_Ref:
                return StackSlotType.ObjRef;

            case Code.Ldarga:
            case Code.Ldarga_S:
            case Code.Ldloca:
            case Code.Ldloca_S:
            case Code.Ldflda:
            case Code.Ldsflda:
            case Code.Ldelema:
            case Code.Unbox:
            case Code.Refanyval:
                return StackSlotType.ByRef;

            case Code.Ldtoken:
            case Code.Mkrefany:
            case Code.Refanytype:
            case Code.Arglist:
                return StackSlotType.Other;

            case Code.Ldarg:
            case Code.Ldarg_S:
            case Code.Ldarg_0:
            case Code.Ldarg_1:
            case Code.Ldarg_2:
            case Code.Ldarg_3:
            {
                var param = instr.Operand as Parameter ?? instr.GetParameter(method.Parameters);
                if (param is null)
                    return StackSlotType.Unknown;
                if (param.IsHiddenThisParameter)
                    return method.DeclaringType?.IsValueType == true ? StackSlotType.ByRef : StackSlotType.ObjRef;
                return ClassifyType(param.Type);
            }

            case Code.Ldloc:
            case Code.Ldloc_S:
            case Code.Ldloc_0:
            case Code.Ldloc_1:
            case Code.Ldloc_2:
            case Code.Ldloc_3:
            {
                var local = instr.Operand as Local ?? instr.GetLocal(body.Variables);
                return local is null ? StackSlotType.Unknown : ClassifyType(local.Type);
            }

            case Code.Ldfld:
            case Code.Ldsfld:
                return instr.Operand is IField field
                    ? ClassifyType(SubstituteMemberType(field.FieldSig?.Type, field.DeclaringType, methodArgs: null))
                    : StackSlotType.Unknown;

            case Code.Ldobj:
            case Code.Ldelem:
            case Code.Unbox_Any:
                return instr.Operand is ITypeDefOrRef typeRef
                    ? ClassifyType(typeRef.ToTypeSig())
                    : StackSlotType.Unknown;

            case Code.Add:
            case Code.Add_Ovf:
            case Code.Add_Ovf_Un:
                return ClassifyAddSub(isSub: false, stackBefore[^2], stackBefore[^1]);

            case Code.Sub:
            case Code.Sub_Ovf:
            case Code.Sub_Ovf_Un:
                return ClassifyAddSub(isSub: true, stackBefore[^2], stackBefore[^1]);

            case Code.Mul:
            case Code.Mul_Ovf:
            case Code.Mul_Ovf_Un:
            case Code.Div:
            case Code.Div_Un:
            case Code.Rem:
            case Code.Rem_Un:
                return ClassifyNumericBinary(stackBefore[^2], stackBefore[^1], allowFloat: true);

            case Code.And:
            case Code.Or:
            case Code.Xor:
                return ClassifyNumericBinary(stackBefore[^2], stackBefore[^1], allowFloat: false);

            case Code.Shl:
            case Code.Shr:
            case Code.Shr_Un:
            {
                var value = stackBefore[^2];
                var shift = stackBefore[^1];
                if (shift is not (StackSlotType.Int32 or StackSlotType.NativeInt))
                    return StackSlotType.Unknown;
                return value is StackSlotType.Int32 or StackSlotType.Int64 or StackSlotType.NativeInt
                    ? value
                    : StackSlotType.Unknown;
            }

            case Code.Neg:
                return stackBefore[^1] is StackSlotType.Int32 or StackSlotType.Int64 or StackSlotType.NativeInt or StackSlotType.Float
                    ? stackBefore[^1]
                    : StackSlotType.Unknown;

            case Code.Not:
                return stackBefore[^1] is StackSlotType.Int32 or StackSlotType.Int64 or StackSlotType.NativeInt
                    ? stackBefore[^1]
                    : StackSlotType.Unknown;

            case Code.Call:
            case Code.Callvirt:
                if (instr.Operand is not IMethod called)
                    return StackSlotType.Unknown;
                var methodArgs = (called as MethodSpec)?.GenericInstMethodSig?.GenericArguments;
                return ClassifyType(SubstituteMemberType(called.MethodSig?.RetType, called.DeclaringType, methodArgs));

            case Code.Calli:
                return ClassifyType((instr.Operand as MethodSig)?.RetType);

            case Code.Newobj:
                return instr.Operand is IMethod ctor
                    ? ClassifyType(ctor.DeclaringType?.ToTypeSig())
                    : StackSlotType.Unknown;

            default:
                return StackSlotType.Unknown;
        }
    }

    private static StackSlotType ClassifyAddSub(bool isSub, StackSlotType left, StackSlotType right)
    {
        if (left == StackSlotType.ByRef || right == StackSlotType.ByRef)
            return isSub && left == StackSlotType.ByRef && right == StackSlotType.ByRef
                ? StackSlotType.NativeInt
                : StackSlotType.ByRef;

        return ClassifyNumericBinary(left, right, allowFloat: true);
    }

    private static StackSlotType ClassifyNumericBinary(StackSlotType left, StackSlotType right, bool allowFloat)
    {
        if (left == StackSlotType.Int32 && right == StackSlotType.Int32)
            return StackSlotType.Int32;
        if (left == StackSlotType.Int64 && right == StackSlotType.Int64)
            return StackSlotType.Int64;
        if (left is StackSlotType.Int32 or StackSlotType.NativeInt &&
            right is StackSlotType.Int32 or StackSlotType.NativeInt)
            return StackSlotType.NativeInt;
        if (allowFloat && left == StackSlotType.Float && right == StackSlotType.Float)
            return StackSlotType.Float;
        return StackSlotType.Unknown;
    }

    private static TypeSig? SubstituteMemberType(
        TypeSig? typeSig,
        ITypeDefOrRef? declaringType,
        IList<TypeSig>? methodArgs)
    {
        if (typeSig is null || !typeSig.ContainsGenericParameter)
            return typeSig;

        var typeArgs = (declaringType as TypeSpec)?.TypeSig is GenericInstSig gis
            ? gis.GenericArguments
            : null;
        return SubstituteTypeSig(typeSig, typeArgs, methodArgs);
    }

    private static TypeSig? SubstituteTypeSig(
        TypeSig? sig,
        IList<TypeSig>? typeArgs,
        IList<TypeSig>? methodArgs)
    {
        switch (sig)
        {
            case null:
                return null;
            case GenericVar gv:
                return typeArgs is not null && gv.Number < typeArgs.Count ? typeArgs[(int)gv.Number] : sig;
            case GenericMVar gmv:
                return methodArgs is not null && gmv.Number < methodArgs.Count ? methodArgs[(int)gmv.Number] : sig;
            case GenericInstSig gis:
                return new GenericInstSig(
                    gis.GenericType,
                    gis.GenericArguments.Select(a => SubstituteTypeSig(a, typeArgs, methodArgs)!).ToArray());
            case SZArraySig arr:
                return new SZArraySig(SubstituteTypeSig(arr.Next, typeArgs, methodArgs));
            case ArraySig mdArr:
                return new ArraySig(SubstituteTypeSig(mdArr.Next, typeArgs, methodArgs), mdArr.Rank, mdArr.Sizes, mdArr.LowerBounds);
            case ByRefSig byRef:
                return new ByRefSig(SubstituteTypeSig(byRef.Next, typeArgs, methodArgs));
            case PtrSig ptr:
                return new PtrSig(SubstituteTypeSig(ptr.Next, typeArgs, methodArgs));
            case PinnedSig pinned:
                return new PinnedSig(SubstituteTypeSig(pinned.Next, typeArgs, methodArgs));
            case CModReqdSig modReq:
                return new CModReqdSig(modReq.Modifier, SubstituteTypeSig(modReq.Next, typeArgs, methodArgs));
            case CModOptSig modOpt:
                return new CModOptSig(modOpt.Modifier, SubstituteTypeSig(modOpt.Next, typeArgs, methodArgs));
            default:
                return sig;
        }
    }

    private static StackSlotType ClassifyType(TypeSig? sig)
    {
        if (sig is null)
            return StackSlotType.Unknown;

        sig = sig.RemovePinnedAndModifiers();
        if (sig is null)
            return StackSlotType.Unknown;

        switch (sig.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.Char:
            case ElementType.I1:
            case ElementType.U1:
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.I4:
            case ElementType.U4:
                return StackSlotType.Int32;

            case ElementType.I8:
            case ElementType.U8:
                return StackSlotType.Int64;

            case ElementType.I:
            case ElementType.U:
            case ElementType.Ptr:
            case ElementType.FnPtr:
                return StackSlotType.NativeInt;

            case ElementType.R4:
            case ElementType.R8:
            case ElementType.R:
                return StackSlotType.Float;

            case ElementType.ByRef:
                return StackSlotType.ByRef;

            case ElementType.String:
            case ElementType.Object:
            case ElementType.Class:
            case ElementType.Array:
            case ElementType.SZArray:
                return StackSlotType.ObjRef;

            case ElementType.ValueType:
            {
                var td = sig.TryGetTypeDef() ?? (sig as ClassOrValueTypeSig)?.TypeDefOrRef?.ResolveTypeDef();
                if (td is not null && td.IsEnum)
                {
                    var underlying = td.GetEnumUnderlyingType();
                    if (underlying is not null)
                        return ClassifyType(underlying);
                }

                return StackSlotType.Other;
            }

            case ElementType.GenericInst:
                return sig is GenericInstSig { GenericType: ClassSig }
                    ? StackSlotType.ObjRef
                    : StackSlotType.Other;

            default:
                return StackSlotType.Unknown;
        }
    }

    private static void EmitEncryptedConstant(
        IList<Instruction> instructions,
        ref int instructionIndex,
        byte[] rawBytes,
        byte[] key,
        EncryptionAlgorithm algorithm,
        int indexXor,
        int saltSeed,
        List<byte[]> encryptedConstants,
        MethodDef decryptMethod,
        ref int encryptedCount)
    {
        var index = encryptedConstants.Count;
        encryptedConstants.Add(EncryptConstantBytes(rawBytes, key, algorithm, index, saltSeed));

        ObfuscatorHelpers.SetLdcI4(instructions[instructionIndex], index ^ indexXor);
        instructions.Insert(instructionIndex + 1, Instruction.Create(OpCodes.Call, decryptMethod));
        instructionIndex++;
        encryptedCount++;
    }

    private static bool IsStringDecryptorIndexLoad(
        IList<Instruction> instructions,
        int index,
        PipelineContext context)
    {
        if (index + 1 < instructions.Count &&
            IsStringDecryptorCall(instructions[index + 1], context, out var paramCount1) &&
            paramCount1 is 1 or 2 or 3)
        {
            return true;
        }

        if (index + 2 < instructions.Count &&
            ExtractInt32Value(instructions[index + 1]).HasValue &&
            IsStringDecryptorCall(instructions[index + 2], context, out var paramCount2) &&
            paramCount2 is 2 or 3)
        {
            return true;
        }

        if (index + 3 < instructions.Count &&
            ExtractInt32Value(instructions[index + 1]).HasValue &&
            ExtractInt32Value(instructions[index + 2]).HasValue &&
            IsStringDecryptorCall(instructions[index + 3], context, out var paramCount3) &&
            paramCount3 == 3)
        {
            return true;
        }

        return false;
    }

    private static bool IsStringDecryptorCall(
        Instruction instruction,
        PipelineContext context,
        out int paramCount)
    {
        paramCount = 0;
        if (instruction.OpCode.Code != Code.Call || instruction.Operand is not IMethod method)
            return false;

        if (method.DeclaringType is not TypeDef declaringType)
            return false;

        if (declaringType.Namespace.String != "Obfy.Runtime" ||
            (declaringType.Name.String != "<StringDecryptor>" &&
             declaringType.Name.String != "<UnmanagedStr>") ||
            !RuntimeInjection.IsInjectedHelper(context, declaringType))
        {
            return false;
        }

        paramCount = method.MethodSig?.Params.Count ?? 0;
        return true;
    }

    internal sealed class PendingFallback
    {
        private readonly ModuleDef _module;
        private readonly PipelineContext _context;
        private readonly TypeDef _decryptorType;
        private readonly FieldDef _keyField;
        private readonly byte[] _key;
        private readonly ConstantEncryptionSettings _settings;
        private readonly int _indexXor;
        private readonly int _saltSeed;
        private readonly List<byte[]> _encryptedConstants;
        private readonly MethodDef _decryptInt32;
        private readonly MethodDef _decryptInt64;
        private readonly MethodDef _decryptSingle;
        private readonly MethodDef _decryptDouble;
        private readonly MemberRefUser? _tickCountMethod;
        private int _mbaSplitCounter;
        private readonly int _cctorPrefixCount;
        private readonly int _cctorPrefixLocalCount;
        private readonly HashSet<MethodDef> _skippedMethods;

        public PendingFallback(
            ModuleDef module,
            PipelineContext context,
            TypeDef decryptorType,
            FieldDef keyField,
            byte[] key,
            ConstantEncryptionSettings settings,
            int indexXor,
            int saltSeed,
            List<byte[]> encryptedConstants,
            MethodDef decryptInt32,
            MethodDef decryptInt64,
            MethodDef decryptSingle,
            MethodDef decryptDouble,
            MemberRefUser? tickCountMethod,
            int mbaSplitCounter,
            int cctorPrefixCount,
            int cctorPrefixLocalCount,
            HashSet<MethodDef> skippedMethods)
        {
            _module = module;
            _context = context;
            _decryptorType = decryptorType;
            _keyField = keyField;
            _key = key;
            _settings = settings;
            _indexXor = indexXor;
            _saltSeed = saltSeed;
            _encryptedConstants = encryptedConstants;
            _decryptInt32 = decryptInt32;
            _decryptInt64 = decryptInt64;
            _decryptSingle = decryptSingle;
            _decryptDouble = decryptDouble;
            _tickCountMethod = tickCountMethod;
            _mbaSplitCounter = mbaSplitCounter;
            _cctorPrefixCount = cctorPrefixCount;
            _cctorPrefixLocalCount = cctorPrefixLocalCount;
            _skippedMethods = skippedMethods;
        }

        public int EncryptDroppedMethods(IEnumerable<MethodDef> droppedMethods, CancellationToken cancellationToken)
        {
            var added = 0;
            foreach (var method in droppedMethods)
            {
                if (!_skippedMethods.Remove(method) || !method.HasBody)
                    continue;

                added += EncryptMethodConstants(
                    method,
                    _key,
                    _settings,
                    _indexXor,
                    _saltSeed,
                    _encryptedConstants,
                    _decryptInt32,
                    _decryptInt64,
                    _decryptSingle,
                    _decryptDouble,
                    _tickCountMethod,
                    ref _mbaSplitCounter,
                    _context,
                    cancellationToken);
            }

            if (added > 0 && _encryptedConstants.Count > 0)
            {
                var cctorBody = _decryptorType.FindMethod(".cctor")?.Body;
                var trailingUnmask = cctorBody is not null
                    ? DecryptorIl.ExtractTrailingUnmask(cctorBody, _cctorPrefixCount, _keyField)
                    : null;
                if (!_module.Types.Contains(_decryptorType))
                    RuntimeInjection.AddType(_context, _decryptorType);
                StoreEncryptedConstants(
                    _module, _decryptorType, _encryptedConstants, _cctorPrefixCount, _cctorPrefixLocalCount);
                if (trailingUnmask is { } unmask && cctorBody is not null)
                    DecryptorIl.AppendUnmaskBeforeRet(cctorBody, unmask.LoadKey, unmask.CallUnmask);
            }

            return added;
        }
    }

    #region Value Extraction

    private static int? ExtractInt32Value(Instruction instr)
    {
        return instr.OpCode.Code switch
        {
            Code.Ldc_I4_M1 => -1,
            Code.Ldc_I4_0 => 0,
            Code.Ldc_I4_1 => 1,
            Code.Ldc_I4_2 => 2,
            Code.Ldc_I4_3 => 3,
            Code.Ldc_I4_4 => 4,
            Code.Ldc_I4_5 => 5,
            Code.Ldc_I4_6 => 6,
            Code.Ldc_I4_7 => 7,
            Code.Ldc_I4_8 => 8,
            Code.Ldc_I4_S => instr.Operand switch
            {
                sbyte sb => sb,
                byte b => unchecked((sbyte)b),
                short s => s,
                ushort us => us,
                int i => i,
                IConvertible conv => TryConvertToInt32(conv),
                _ => (int?)null
            },
            Code.Ldc_I4 => instr.Operand switch
            {
                int i => i,
                sbyte sb => sb,
                byte b => b,
                short s => s,
                ushort us => us,
                uint ui => unchecked((int)ui),
                IConvertible conv => TryConvertToInt32(conv),
                _ => (int?)null
            },
            _ => null
        };
    }

    private static int? TryConvertToInt32(IConvertible convertible)
    {
        try
        {
            return convertible.ToInt32(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
        {
            return null;
        }
    }

    private static long? ExtractInt64Value(Instruction instr)
    {
        if (instr.OpCode.Code != Code.Ldc_I8)
            return null;

        return instr.Operand switch
        {
            long l => l,
            ulong ul => unchecked((long)ul),
            int i => i,
            uint ui => ui,
            short s => s,
            ushort us => us,
            sbyte sb => sb,
            byte b => b,
            _ => null
        };
    }

    private static float? ExtractSingleValue(Instruction instr)
    {
        if (instr.OpCode.Code == Code.Ldc_R4 && instr.Operand is float f)
            return f;
        return null;
    }

    private static double? ExtractDoubleValue(Instruction instr)
    {
        if (instr.OpCode.Code == Code.Ldc_R8 && instr.Operand is double d)
            return d;
        return null;
    }

    #endregion

    #region Skip Logic

    private static bool ShouldSkipInt32(int value, ConstantEncryptionSettings settings)
    {
        // Math.Abs(int.MinValue) throws. That magnitude is above every int threshold.
        if (value == int.MinValue)
            return false;

        var magnitude = value < 0 ? -value : value;
        return magnitude < settings.IntegerThreshold;
    }

    private static bool ShouldSkipInt64(long value, ConstantEncryptionSettings settings)
    {
        // Math.Abs(long.MinValue) throws. That magnitude is above every long threshold.
        if (value == long.MinValue)
            return false;

        var magnitude = value < 0 ? -value : value;
        return magnitude < settings.LongThreshold;
    }

    private static bool ShouldSkipSingle(float value, ConstantEncryptionSettings settings)
    {
        if (!settings.SkipCommonFloats)
            return false;
        // Preserve negative zero (-0.0f) while skipping +0.0f, 1.0f, -1.0f.
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        return BitConverter.SingleToInt32Bits(value) == 0 || value == 1.0f || value == -1.0f;
    }

    private static bool ShouldSkipDouble(double value, ConstantEncryptionSettings settings)
    {
        if (!settings.SkipCommonDoubles)
            return false;
        // Preserve negative zero (-0.0) while skipping +0.0, 1.0, -1.0.
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        return BitConverter.DoubleToInt64Bits(value) == 0 || value == 1.0 || value == -1.0;
    }

    #endregion

    #region Encryption

    private static byte[] EncryptConstantBytes(
        byte[] bytes, byte[] key, EncryptionAlgorithm algorithm, int index, int saltSeed) =>
        algorithm switch
        {
            EncryptionAlgorithm.Xor => EncryptBytesXor(bytes, key, index, saltSeed),
            EncryptionAlgorithm.Aes256 => EncryptionHelper.EncryptBytes(bytes, key, algorithm),
            _ => throw new ArgumentException($"Unknown algorithm: {algorithm}")
        };

    internal static byte[] EncryptBytesXor(byte[] data, byte[] key, int index, int saltSeed = 0)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length == 0)
            throw new ArgumentException("Encryption key must not be empty.", nameof(key));

        var result = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            unchecked
            {
                var k0 = (uint)key[(int)(((uint)i + (uint)index) % (uint)key.Length)];
                var k1 = (uint)key[(int)(((uint)i + (uint)(index * 7) + 13u) % (uint)key.Length)];
                var s = (uint)saltSeed ^ (uint)(index * 0x9E3779B9u) ^ (uint)(i * 0x85EBCA6Bu);
                s += k0 ^ (k1 << 8);
                s ^= s >> 15;
                s *= 0x85EBCA6Bu;
                s ^= s >> 13;
                s += (uint)saltSeed >> 7;
                s *= 0xC2B2AE35u;
                s ^= s >> 16;
                var ks = (byte)(s ^ (s >> 8));
                result[i] = (byte)(data[i] ^ ks);
            }
        }

        return result;
    }

    #endregion

    #region Decryptor Injection

    private static TypeDef CreateDecryptorType(
        ModuleDef module,
        EncryptionAlgorithm algorithm,
        int saltSeed,
        out FieldDef keyField,
        out FieldDef indexXorField)
    {
        // Create internal static class for decryption
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<ConstantDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

        // Add key field
        keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        indexXorField = new FieldDefUser(
            "_x",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(indexXorField);

        // Add encrypted data field (byte[][])
        var byteArrayType = new SZArraySig(module.CorLibTypes.Byte);
        var dataField = new FieldDefUser(
            "_d",
            new FieldSig(new SZArraySig(byteArrayType)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(dataField);

        // Per-index decrypted value caches and initialization bitmask (allocated in .cctor).
        var maskField = new FieldDefUser(
            "_cm",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        var intCacheField = new FieldDefUser(
            "_ci",
            new FieldSig(new SZArraySig(module.CorLibTypes.Int32)),
            FieldAttributes.Private | FieldAttributes.Static);
        var longCacheField = new FieldDefUser(
            "_cl",
            new FieldSig(new SZArraySig(module.CorLibTypes.Int64)),
            FieldAttributes.Private | FieldAttributes.Static);
        var floatCacheField = new FieldDefUser(
            "_cf",
            new FieldSig(new SZArraySig(module.CorLibTypes.Single)),
            FieldAttributes.Private | FieldAttributes.Static);
        var doubleCacheField = new FieldDefUser(
            "_cd",
            new FieldSig(new SZArraySig(module.CorLibTypes.Double)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(maskField);
        typeDef.Fields.Add(intCacheField);
        typeDef.Fields.Add(longCacheField);
        typeDef.Fields.Add(floatCacheField);
        typeDef.Fields.Add(doubleCacheField);

        // Algorithm-aware decryptor: AES uses per-entry random IV; XOR mixes the constant index
        // and per-build saltSeed via a 32-bit ARX function so identical/short constants never share a static pad.
        var isAes = algorithm == EncryptionAlgorithm.Aes256;
        var bytesDecrypt = isAes
            ? DecryptorIl.CreateAesDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static)
            : DecryptorIl.CreateIndexedXorDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static, saltSeed);
        typeDef.Methods.Add(bytesDecrypt);

        // Add decrypt methods for each type
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptInt32", module.CorLibTypes.Int32, "ToInt32",
            keyField, indexXorField, dataField, intCacheField, maskField, OpCodes.Ldelem_I4, OpCodes.Stelem_I4, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptInt64", module.CorLibTypes.Int64, "ToInt64",
            keyField, indexXorField, dataField, longCacheField, maskField, OpCodes.Ldelem_I8, OpCodes.Stelem_I8, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptSingle", module.CorLibTypes.Single, "ToSingle",
            keyField, indexXorField, dataField, floatCacheField, maskField, OpCodes.Ldelem_R4, OpCodes.Stelem_R4, bytesDecrypt, passIndex: !isAes));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptDouble", module.CorLibTypes.Double, "ToDouble",
            keyField, indexXorField, dataField, doubleCacheField, maskField, OpCodes.Ldelem_R8, OpCodes.Stelem_R8, bytesDecrypt, passIndex: !isAes));

        return typeDef;
    }

    private static MethodDef InitializeDecryptorCctor(
        ModuleDef module,
        TypeDef typeDef,
        FieldDef keyField,
        FieldDef indexXorField,
        byte[] embeddedKey,
        int indexXor,
        out int cctorPrefixCount,
        out int cctorPrefixLocalCount)
    {
        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody { InitLocals = true };
        cctor.Body = cctorBody;
        DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, embeddedKey);
        cctorBody.Instructions.Add(Instruction.CreateLdcI4(indexXor));
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stsfld, indexXorField));
        cctorPrefixCount = cctorBody.Instructions.Count;
        cctorPrefixLocalCount = cctorBody.Variables.Count;
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);
        return cctor;
    }

    /// <summary>
    /// Emits a cached decrypt method of the form:
    /// index = arg0 ^ _x;
    /// if (_cm[index] != 0) return _cache[index];
    /// value = BitConverter.To&lt;T&gt;(D(_d[index], _k[, index]), 0);
    /// _cache[index] = value; VolatileWrite(_cm, index, 1); return value;
    /// </summary>
    private static MethodDef CreateNumericDecryptMethod(
        ModuleDef module,
        string methodName,
        CorLibTypeSig returnType,
        string bitConverterMethod,
        FieldDef keyField,
        FieldDef indexXorField,
        FieldDef dataField,
        FieldDef cacheField,
        FieldDef maskField,
        OpCode ldElemOp,
        OpCode stElemOp,
        MethodDef bytesDecrypt,
        bool passIndex)
    {
        var method = new MethodDefUser(
            methodName,
            MethodSig.CreateStatic(returnType, module.CorLibTypes.Int32),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var indexLocal = new Local(module.CorLibTypes.Int32);
        var valueLocal = new Local(returnType);
        body.Variables.Add(indexLocal);
        body.Variables.Add(valueLocal);

        var bitConverterRef = FrameworkReferences.Type(module, "System", "BitConverter");
        var toValue = new MemberRefUser(
            module,
            bitConverterMethod,
            MethodSig.CreateStatic(returnType, new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.Int32),
            bitConverterRef);

        var byteTypeRef = module.CorLibTypes.Byte.TypeDefOrRef;
        var missLabel = Instruction.Create(OpCodes.Ldsfld, dataField);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, indexXorField));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, indexLocal));

        // Volatile-acquire check on _cm[index]: ensures _cache[index] write is visible before reading.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, maskField));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, missLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, maskField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelema, byteTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, missLabel));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, cacheField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(ldElemOp));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // Cache miss: decrypt, store into typed cache first, then release-publish via volatile _cm[index] = 1.
        body.Instructions.Add(missLabel); // ldsfld _d
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        if (passIndex)
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, bytesDecrypt));
        body.Instructions.Add(Instruction.CreateLdcI4(0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, toValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, valueLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, cacheField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, valueLocal));
        body.Instructions.Add(Instruction.Create(stElemOp));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, maskField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelema, byteTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stind_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, valueLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static void StoreEncryptedConstants(
        ModuleDef module,
        TypeDef decryptorType,
        List<byte[]> constants,
        int cctorPrefixCount,
        int cctorPrefixLocalCount)
    {
        var dataField = decryptorType.FindField("_d");
        var cctor = decryptorType.FindMethod(".cctor");

        if (cctor?.Body == null || dataField == null)
            throw new InvalidOperationException("Constant decryptor storage is missing; refusing to emit a broken assembly.");

        var body = cctor.Body;
        DecryptorIl.ResetRvaStorage(decryptorType, body, cctorPrefixCount, cctorPrefixLocalCount);
        DecryptorIl.EmitByteArrayArray(body, module, dataField, constants);
        EmitArrayFieldInit(body, decryptorType.FindField("_cm"), module.CorLibTypes.Byte.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_ci"), module.CorLibTypes.Int32.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_cl"), module.CorLibTypes.Int64.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_cf"), module.CorLibTypes.Single.TypeDefOrRef, constants.Count);
        EmitArrayFieldInit(body, decryptorType.FindField("_cd"), module.CorLibTypes.Double.TypeDefOrRef, constants.Count);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
    }

    private static void EmitArrayFieldInit(CilBody body, FieldDef? field, ITypeDefOrRef elementType, int length)
    {
        if (field == null)
            return;

        body.Instructions.Add(Instruction.CreateLdcI4(length));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, elementType));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, field));
    }

    #endregion
}
