using System.Buffers.Binary;
using System.Numerics;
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
            var keySchedule = BuildStatelessKeySchedule(key, indexXor);

            // Store encrypted constants (used by Aes256 table mode; Xor uses stateless register-only ARX)
            var encryptedConstants = new List<byte[]>();
            var decryptorCallsEmitted = 0;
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
            // and adding to module until at least one decryptor call is emitted so 0-item or MBA-only runs leave no dead decryptor.
            var decryptorType = CreateDecryptorType(
                module,
                settings.Algorithm,
                out var keyField,
                out var indexXorField,
                out var roundFields);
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
            var skipNativeOffload = NativeOffloadObfuscator.SelectEligibleSet(context);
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

                    if (skipNativeOffload.Contains(method))
                        continue;

                    if (skipVirtualized is not null && skipVirtualized.Contains(method))
                    {
                        skippedForVm?.Add(method);
                        continue;
                    }

                    stats.ConstantsEncrypted += EncryptMethodConstants(
                        method,
                        key,
                        keySchedule,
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
                        ref decryptorCallsEmitted,
                        context,
                        cancellationToken);
                }
            }

            var cctorPrefixCount = 0;
            var cctorPrefixLocalCount = 0;
            var boundAtOrigin = false;

            if (decryptorCallsEmitted > 0)
            {
                var bridgeSecret = context.IntegrityBridgeSecret;
                var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
                var cctor = InitializeDecryptorCctor(
                    module, decryptorType, keyField, indexXorField, roundFields,
                    embeddedKey, keySchedule, settings.Algorithm,
                    out cctorPrefixCount, out cctorPrefixLocalCount);
                if (bridgeSecret is { Length: 32 })
                    context.IntegrityBoundKeyFields.Add((cctor, keyField));

                RuntimeInjection.AddType(context, decryptorType);
                if (settings.Algorithm == EncryptionAlgorithm.Aes256)
                    StoreEncryptedConstants(module, decryptorType, encryptedConstants, cctorPrefixCount, cctorPrefixLocalCount);
                boundAtOrigin = true;
            }
            else if (skippedForVm is { Count: > 0 })
            {
                // Defer AntiTamper bridge masking until P24 when PendingFallback emits the decryptor.
                InitializeDecryptorCctor(
                    module, decryptorType, keyField, indexXorField, roundFields,
                    key, keySchedule, settings.Algorithm,
                    out cctorPrefixCount, out cctorPrefixLocalCount);
            }

            if (skippedForVm is { Count: > 0 })
            {
                context.ConstantEncryptionFallback = new PendingFallback(
                    module,
                    context,
                    decryptorType,
                    keyField,
                    indexXorField,
                    roundFields,
                    key,
                    keySchedule,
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
                    decryptorCallsEmitted,
                    cctorPrefixCount,
                    cctorPrefixLocalCount,
                    boundAtOrigin,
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

    internal readonly record struct StatelessKeySchedule(
        ulong R0,
        ulong R1,
        ulong R2,
        ulong R3,
        int IndexXor,
        long IndexXor64);

    private static StatelessKeySchedule BuildStatelessKeySchedule(byte[] key, int indexXor)
    {
        var r0 = BinaryPrimitives.ReadUInt64LittleEndian(key.AsSpan(0, 8));
        var r1 = BinaryPrimitives.ReadUInt64LittleEndian(key.AsSpan(8, 8));
        var r2 = BinaryPrimitives.ReadUInt64LittleEndian(key.AsSpan(16, 8));
        var r3 = BinaryPrimitives.ReadUInt64LittleEndian(key.AsSpan(24, 8));
        var u = (uint)indexXor;
        var indexXor64 = unchecked((long)(((ulong)u << 32) | u));
        return new StatelessKeySchedule(r0, r1, r2, r3, indexXor, indexXor64);
    }

    private static int EncryptMethodConstants(
        MethodDef method,
        byte[] key,
        in StatelessKeySchedule keySchedule,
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
        ref int decryptorCallsEmitted,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        var encryptedCount = 0;
        var mbaApplied = false;
        Local? tmpA = null;
        Local? tmpB = null;
        Local? tmpL = null;
        Local? tmpL2 = null;
        HashSet<Instruction>? mbaBinaryInstructions = null;

        if (settings.EnableMbaExpressions)
        {
            var binaryMbaCount = ApplyBinaryMbaExpressions(
                method,
                ref tmpA,
                ref tmpB,
                ref tmpL,
                ref tmpL2,
                out mbaBinaryInstructions,
                cancellationToken);
            if (binaryMbaCount > 0)
            {
                encryptedCount += binaryMbaCount;
                mbaApplied = true;
            }
        }

        var isStatelessXor = settings.Algorithm == EncryptionAlgorithm.Xor;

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
                        if (isStatelessXor)
                        {
                            EmitStatelessEncryptedInt32(
                                instructions, ref i, intValue.Value, keySchedule, decryptInt32,
                                ref encryptedCount, ref decryptorCallsEmitted);
                        }
                        else
                        {
                            EmitEncryptedConstant(
                                instructions, ref i, BitConverter.GetBytes(intValue.Value), key, settings.Algorithm,
                                indexXor, saltSeed, encryptedConstants, decryptInt32, ref encryptedCount, ref decryptorCallsEmitted);
                        }
                        continue;
                    }
                }
            }

            if (settings.EncryptLongs || settings.EnableMbaExpressions)
            {
                var longValue = ExtractInt64Value(instr);
                if (longValue.HasValue && !ShouldSkipInt64(longValue.Value, settings))
                {
                    var useMba = settings.EnableMbaExpressions &&
                                 tickCountMethod is not null &&
                                 (!settings.EncryptLongs || (mbaSplitCounter++ & 1) == 0);
                    if (useMba)
                    {
                        tmpL ??= AddInt64Local(method);
                        EmitMbaInt64Constant(instructions, ref i, longValue.Value, tickCountMethod!, tmpL, ref encryptedCount);
                        mbaApplied = true;
                        continue;
                    }

                    if (settings.EncryptLongs)
                    {
                        if (isStatelessXor)
                        {
                            EmitStatelessEncryptedInt64(
                                instructions, ref i, longValue.Value, keySchedule, decryptInt64,
                                ref encryptedCount, ref decryptorCallsEmitted);
                        }
                        else
                        {
                            EmitEncryptedConstant(
                                instructions, ref i, BitConverter.GetBytes(longValue.Value), key, settings.Algorithm,
                                indexXor, saltSeed, encryptedConstants, decryptInt64, ref encryptedCount, ref decryptorCallsEmitted);
                        }
                        continue;
                    }
                }
            }

            if (settings.EncryptFloats)
            {
                var floatValue = ExtractSingleValue(instr);
                if (floatValue.HasValue && !ShouldSkipSingle(floatValue.Value, settings))
                {
                    if (isStatelessXor)
                    {
                        EmitStatelessEncryptedInt32(
                            instructions, ref i, BitConverter.SingleToInt32Bits(floatValue.Value), keySchedule, decryptSingle,
                            ref encryptedCount, ref decryptorCallsEmitted);
                    }
                    else
                    {
                        EmitEncryptedConstant(
                            instructions, ref i, BitConverter.GetBytes(floatValue.Value), key, settings.Algorithm,
                            indexXor, saltSeed, encryptedConstants, decryptSingle, ref encryptedCount, ref decryptorCallsEmitted);
                    }
                    continue;
                }
            }

            if (settings.EncryptDoubles)
            {
                var doubleValue = ExtractDoubleValue(instr);
                if (doubleValue.HasValue && !ShouldSkipDouble(doubleValue.Value, settings))
                {
                    if (isStatelessXor)
                    {
                        EmitStatelessEncryptedInt64(
                            instructions, ref i, BitConverter.DoubleToInt64Bits(doubleValue.Value), keySchedule, decryptDouble,
                            ref encryptedCount, ref decryptorCallsEmitted);
                    }
                    else
                    {
                        EmitEncryptedConstant(
                            instructions, ref i, BitConverter.GetBytes(doubleValue.Value), key, settings.Algorithm,
                            indexXor, saltSeed, encryptedConstants, decryptDouble, ref encryptedCount, ref decryptorCallsEmitted);
                    }
                    continue;
                }
            }
        }

        // Fix branch targets and instruction offsets after modifications
        if (encryptedCount > 0)
        {
            body.SimplifyBranches();
            body.OptimizeBranches();

            if (mbaApplied || isStatelessXor)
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

    private static Local AddInt64Local(MethodDef method)
    {
        var local = new Local(method.Module.CorLibTypes.Int64);
        method.Body.Variables.Add(local);
        return local;
    }

    private static void EmitMbaInt64Constant(
        IList<Instruction> instructions,
        ref int instructionIndex,
        long value,
        MemberRefUser tickCountMethod,
        Local tmpL,
        ref int encryptedCount)
    {
        long k1;
        do
        {
            k1 = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8));
        }
        while (k1 == 0 || k1 == value);

        // AUD-014: Randomized multi-variant Int64 MBA constant encoding with diversified opaque-zero terms.
        // Mutating the original instruction in-place preserves any branch targets landing on it.
        var original = instructions[instructionIndex];
        original.OpCode = OpCodes.Ldc_I8;
        original.Operand = k1;

        var tail = new List<Instruction>(40);
        EmitOpaqueZero32(tail, tickCountMethod);
        tail.Add(Instruction.Create(OpCodes.Conv_I8));
        tail.Add(Instruction.Create(OpCodes.Xor));
        tail.Add(Instruction.Create(OpCodes.Stloc, tmpL));

        MbaOp op;
        long k2;
        switch (RandomNumberGenerator.GetInt32(3))
        {
            case 0:
                op = MbaOp.Add;
                k2 = unchecked(value - k1);
                break;
            case 1:
                op = MbaOp.Sub;
                k2 = unchecked(k1 - value);
                break;
            default:
                op = MbaOp.Xor;
                k2 = value ^ k1;
                break;
        }

        var expr = ExpandMbaOp(op, MbaExpr.VarA, MbaExpr.Const(k2), is64: true);
        var budget = 1;
        expr = ExpandSecondLevel(expr, is64: true, ref budget);
        EmitMbaExpr(tail, expr, tmpL, tmpL, is64: true);

        for (var j = 0; j < tail.Count; j++)
            instructions.Insert(instructionIndex + 1 + j, tail[j]);

        instructionIndex += tail.Count;
        encryptedCount++;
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

        // AUD-014: Randomized multi-variant Int32 MBA constant encoding with diversified opaque-zero terms.
        // Mutating the original instruction in-place preserves any branch targets landing on it.
        ObfuscatorHelpers.SetLdcI4(instructions[instructionIndex], k1);

        var tail = new List<Instruction>(40);
        EmitOpaqueZero32(tail, tickCountMethod);
        tail.Add(Instruction.Create(OpCodes.Xor));
        tail.Add(Instruction.Create(OpCodes.Stloc, tmpA));

        MbaOp op;
        int k2;
        switch (RandomNumberGenerator.GetInt32(3))
        {
            case 0:
                op = MbaOp.Add;
                k2 = unchecked(value - k1);
                break;
            case 1:
                op = MbaOp.Sub;
                k2 = unchecked(k1 - value);
                break;
            default:
                op = MbaOp.Xor;
                k2 = value ^ k1;
                break;
        }

        var expr = ExpandMbaOp(op, MbaExpr.VarA, MbaExpr.Const(k2), is64: false);
        var budget = 1;
        expr = ExpandSecondLevel(expr, is64: false, ref budget);
        EmitMbaExpr(tail, expr, tmpA, tmpA, is64: false);

        for (var j = 0; j < tail.Count; j++)
            instructions.Insert(instructionIndex + 1 + j, tail[j]);

        instructionIndex += tail.Count;
        encryptedCount++;
    }

    private static void EmitOpaqueZero32(List<Instruction> list, MemberRefUser tickCountMethod)
    {
        list.Add(Instruction.Create(OpCodes.Call, tickCountMethod));
        switch (RandomNumberGenerator.GetInt32(3))
        {
            case 0:
                // (t * (t + 1)) & 1 == 0
                list.Add(Instruction.Create(OpCodes.Dup));
                list.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                list.Add(Instruction.Create(OpCodes.Add));
                list.Add(Instruction.Create(OpCodes.Mul));
                list.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                list.Add(Instruction.Create(OpCodes.And));
                break;
            case 1:
                // (((t | 1) * (t | 1)) - 1) & 7 == 0 (odd^2 == 1 mod 8)
                list.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                list.Add(Instruction.Create(OpCodes.Or));
                list.Add(Instruction.Create(OpCodes.Dup));
                list.Add(Instruction.Create(OpCodes.Mul));
                list.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                list.Add(Instruction.Create(OpCodes.Sub));
                list.Add(Instruction.Create(OpCodes.Ldc_I4_7));
                list.Add(Instruction.Create(OpCodes.And));
                break;
            default:
                // (t * t) & 2 == 0 (squares mod 4 are 0 or 1)
                list.Add(Instruction.Create(OpCodes.Dup));
                list.Add(Instruction.Create(OpCodes.Mul));
                list.Add(Instruction.Create(OpCodes.Ldc_I4_2));
                list.Add(Instruction.Create(OpCodes.And));
                break;
        }
    }

    private static int ApplyBinaryMbaExpressions(
        MethodDef method,
        ref Local? tmpA,
        ref Local? tmpB,
        ref Local? tmpL1,
        ref Local? tmpL2,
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

        List<(int Index, Code OpCode, bool IsInt64)>? targets = null;
        for (var i = 0; i < instructions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var code = instructions[i].OpCode.Code;
            if (code is not (Code.Add or Code.Sub or Code.Xor or Code.And or Code.Or or Code.Mul))
                continue;

            if (i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1]))
                continue;

            var stack = stateBefore[i];
            if (stack is null || stack.Length < 2)
                continue;

            if (stack[^1] == StackSlotType.Int32 && stack[^2] == StackSlotType.Int32)
            {
                targets ??= new List<(int, Code, bool)>();
                targets.Add((i, code, false));
            }
            else if (stack[^1] == StackSlotType.Int64 && stack[^2] == StackSlotType.Int64)
            {
                targets ??= new List<(int, Code, bool)>();
                targets.Add((i, code, true));
            }
        }

        if (targets is null || targets.Count == 0)
            return 0;

        syntheticInstructions = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);

        // Rewrite in reverse order so earlier indices stay valid and branch targets on the original instruction are kept.
        for (var t = targets.Count - 1; t >= 0; t--)
        {
            var (idx, opCode, is64) = targets[t];
            var instr = instructions[idx];

            Local localA;
            Local localB;
            if (is64)
            {
                tmpL1 ??= AddInt64Local(method);
                tmpL2 ??= AddInt64Local(method);
                localA = tmpL1;
                localB = tmpL2;
            }
            else
            {
                tmpA ??= AddInt32Local(method);
                tmpB ??= AddInt32Local(method);
                localA = tmpA;
                localB = tmpB;
            }

            instr.OpCode = OpCodes.Stloc;
            instr.Operand = localB;
            syntheticInstructions.Add(instr);

            var seq = BuildMultiLevelBinaryMbaSequence(opCode, localA, localB, is64);
            for (var j = 0; j < seq.Count; j++)
            {
                instructions.Insert(idx + 1 + j, seq[j]);
                syntheticInstructions.Add(seq[j]);
            }
        }

        return targets.Count;
    }

    private enum MbaOp : byte { Add, Sub, Xor, And, Or, Mul }

    private enum MbaNodeKind : byte { VarA, VarB, Const, Not, Shl1, Bin }

    private sealed class MbaExpr
    {
        public static readonly MbaExpr VarA = new(MbaNodeKind.VarA);
        public static readonly MbaExpr VarB = new(MbaNodeKind.VarB);

        public MbaNodeKind Kind { get; }
        public long Value { get; }
        public MbaOp Op { get; }
        public MbaExpr? Left { get; }
        public MbaExpr? Right { get; }
        public int Size { get; }

        private MbaExpr(MbaNodeKind kind, long value = 0, MbaOp op = default, MbaExpr? left = null, MbaExpr? right = null)
        {
            Kind = kind;
            Value = value;
            Op = op;
            Left = left;
            Right = right;
            Size = 1 + (left?.Size ?? 0) + (right?.Size ?? 0);
        }

        public static MbaExpr Const(long value) => new(MbaNodeKind.Const, value: value);
        public static MbaExpr Not(MbaExpr child) => new(MbaNodeKind.Not, left: child);
        public static MbaExpr Shl1(MbaExpr child) => new(MbaNodeKind.Shl1, left: child);
        public static MbaExpr Bin(MbaOp op, MbaExpr left, MbaExpr right) => new(MbaNodeKind.Bin, op: op, left: left, right: right);
    }

    private static List<Instruction> BuildMultiLevelBinaryMbaSequence(Code opCode, Local tmpA, Local tmpB, bool is64)
    {
        var rootOp = opCode switch
        {
            Code.Add => MbaOp.Add,
            Code.Sub => MbaOp.Sub,
            Code.Xor => MbaOp.Xor,
            Code.Or => MbaOp.Or,
            Code.And => MbaOp.And,
            Code.Mul => MbaOp.Mul,
            _ => throw new ArgumentOutOfRangeException(nameof(opCode), opCode, "Unsupported MBA binary opcode.")
        };

        // Level 1: expand the target binary op using a randomized identity.
        var expr = ExpandMbaOp(rootOp, MbaExpr.VarA, MbaExpr.VarB, is64);

        // Level 2: recursively expand up to 2 eligible sub-operations to break 1-level textbook signatures.
        var budget = 2;
        expr = ExpandSecondLevel(expr, is64, ref budget);

        var seq = new List<Instruction>(48)
        {
            Instruction.Create(OpCodes.Stloc, tmpA)
        };
        EmitMbaExpr(seq, expr, tmpA, tmpB, is64);
        return seq;
    }

    private static MbaExpr ExpandMbaOp(MbaOp op, MbaExpr x, MbaExpr y, bool is64)
    {
        switch (op)
        {
            case MbaOp.Add:
                return RandomNumberGenerator.GetInt32(4) switch
                {
                    // (x ^ y) + ((x & y) << 1)
                    0 => MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.Xor, x, y), MbaExpr.Shl1(MbaExpr.Bin(MbaOp.And, x, y))),
                    // (x | y) + (x & y)
                    1 => MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.Or, x, y), MbaExpr.Bin(MbaOp.And, x, y)),
                    // ((x | y) << 1) - (x ^ y)
                    2 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Shl1(MbaExpr.Bin(MbaOp.Or, x, y)), MbaExpr.Bin(MbaOp.Xor, x, y)),
                    // (x - ~y) - 1
                    _ => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Sub, x, MbaExpr.Not(y)), MbaExpr.Const(1))
                };

            case MbaOp.Sub:
                return RandomNumberGenerator.GetInt32(4) switch
                {
                    // (x ^ ~y) + ((x & ~y) << 1) + 1
                    0 => MbaExpr.Bin(MbaOp.Add,
                        MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.Xor, x, MbaExpr.Not(y)), MbaExpr.Shl1(MbaExpr.Bin(MbaOp.And, x, MbaExpr.Not(y)))),
                        MbaExpr.Const(1)),
                    // (x ^ y) - ((~x & y) << 1)
                    1 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Xor, x, y), MbaExpr.Shl1(MbaExpr.Bin(MbaOp.And, MbaExpr.Not(x), y))),
                    // (x & ~y) - (~x & y)
                    2 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.And, x, MbaExpr.Not(y)), MbaExpr.Bin(MbaOp.And, MbaExpr.Not(x), y)),
                    // (x + ~y) + 1
                    _ => MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.Add, x, MbaExpr.Not(y)), MbaExpr.Const(1))
                };

            case MbaOp.Xor:
                return RandomNumberGenerator.GetInt32(4) switch
                {
                    // (x | y) - (x & y)
                    0 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Or, x, y), MbaExpr.Bin(MbaOp.And, x, y)),
                    // (x + y) - ((x & y) << 1)
                    1 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Add, x, y), MbaExpr.Shl1(MbaExpr.Bin(MbaOp.And, x, y))),
                    // ((x | y) << 1) - (x + y)
                    2 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Shl1(MbaExpr.Bin(MbaOp.Or, x, y)), MbaExpr.Bin(MbaOp.Add, x, y)),
                    // (x & ~y) + (~x & y)
                    _ => MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.And, x, MbaExpr.Not(y)), MbaExpr.Bin(MbaOp.And, MbaExpr.Not(x), y))
                };

            case MbaOp.Or:
                return RandomNumberGenerator.GetInt32(4) switch
                {
                    // (x ^ y) + (x & y)
                    0 => MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.Xor, x, y), MbaExpr.Bin(MbaOp.And, x, y)),
                    // (x + y) - (x & y)
                    1 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Add, x, y), MbaExpr.Bin(MbaOp.And, x, y)),
                    // (x & ~y) + y
                    2 => MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.And, x, MbaExpr.Not(y)), y),
                    // (~x & y) + x
                    _ => MbaExpr.Bin(MbaOp.Add, MbaExpr.Bin(MbaOp.And, MbaExpr.Not(x), y), x)
                };

            case MbaOp.And:
                return RandomNumberGenerator.GetInt32(4) switch
                {
                    // (x + y) - (x | y)
                    0 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Add, x, y), MbaExpr.Bin(MbaOp.Or, x, y)),
                    // (x | y) - (x ^ y)
                    1 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Or, x, y), MbaExpr.Bin(MbaOp.Xor, x, y)),
                    // (~x | y) - ~x
                    2 => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Or, MbaExpr.Not(x), y), MbaExpr.Not(x)),
                    // (x | ~y) - ~y
                    _ => MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Or, x, MbaExpr.Not(y)), MbaExpr.Not(y))
                };

            case MbaOp.Mul:
                switch (RandomNumberGenerator.GetInt32(3))
                {
                    case 0:
                        // (~x * ~y) - (x + y) - 1 == x * y (mod 2^w)
                        return MbaExpr.Bin(MbaOp.Sub,
                            MbaExpr.Bin(MbaOp.Sub, MbaExpr.Bin(MbaOp.Mul, MbaExpr.Not(x), MbaExpr.Not(y)), MbaExpr.Bin(MbaOp.Add, x, y)),
                            MbaExpr.Const(1));

                    case 1:
                    {
                        // Bit-partition bilinear split: ((x & m) * y) + ((x & ~m) * y) == x * y (mod 2^w)
                        var mask = GenerateNonTrivialMask(is64);
                        return MbaExpr.Bin(MbaOp.Add,
                            MbaExpr.Bin(MbaOp.Mul, MbaExpr.Bin(MbaOp.And, x, MbaExpr.Const(mask)), y),
                            MbaExpr.Bin(MbaOp.Mul, MbaExpr.Bin(MbaOp.And, x, MbaExpr.Const(~mask)), y));
                    }

                    default:
                    {
                        // Constant-shifted bilinear: ((x + c) * y) - (c * y) == x * y (mod 2^w)
                        var c = GenerateNonTrivialMask(is64);
                        return MbaExpr.Bin(MbaOp.Sub,
                            MbaExpr.Bin(MbaOp.Mul, MbaExpr.Bin(MbaOp.Add, x, MbaExpr.Const(c)), y),
                            MbaExpr.Bin(MbaOp.Mul, MbaExpr.Const(c), y));
                    }
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported MBA operator.");
        }
    }

    private static long GenerateNonTrivialMask(bool is64)
    {
        if (is64)
        {
            long v;
            do
            {
                v = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8));
            }
            while (v == 0 || v == -1);
            return v;
        }
        else
        {
            int v;
            do
            {
                v = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
            }
            while (v == 0 || v == -1);
            return v;
        }
    }

    private static MbaExpr ExpandSecondLevel(MbaExpr node, bool is64, ref int budget)
    {
        if (budget <= 0)
            return node;

        switch (node.Kind)
        {
            case MbaNodeKind.Not:
                return MbaExpr.Not(ExpandSecondLevel(node.Left!, is64, ref budget));
            case MbaNodeKind.Shl1:
                return MbaExpr.Shl1(ExpandSecondLevel(node.Left!, is64, ref budget));
            case MbaNodeKind.Bin:
            {
                var left = node.Left!;
                var right = node.Right!;

                // Expand eligible children first so the top-level structure also gets multi-level nesting.
                var newLeft = TryExpandChild(left, is64, ref budget);
                var newRight = TryExpandChild(right, is64, ref budget);
                return ReferenceEquals(newLeft, left) && ReferenceEquals(newRight, right)
                    ? node
                    : MbaExpr.Bin(node.Op, newLeft, newRight);
            }
            default:
                return node;
        }
    }

    private static MbaExpr TryExpandChild(MbaExpr child, bool is64, ref int budget)
    {
        if (budget <= 0)
            return child;

        if (child.Kind == MbaNodeKind.Bin &&
            child.Op != MbaOp.Mul &&
            child.Left!.Size + child.Right!.Size <= 6)
        {
            budget--;
            return ExpandMbaOp(child.Op, child.Left, child.Right, is64);
        }

        if (child.Kind is MbaNodeKind.Not or MbaNodeKind.Shl1 or MbaNodeKind.Bin)
            return ExpandSecondLevel(child, is64, ref budget);

        return child;
    }

    private static void EmitMbaExpr(List<Instruction> seq, MbaExpr node, Local tmpA, Local tmpB, bool is64)
    {
        switch (node.Kind)
        {
            case MbaNodeKind.VarA:
                seq.Add(Instruction.Create(OpCodes.Ldloc, tmpA));
                break;
            case MbaNodeKind.VarB:
                seq.Add(Instruction.Create(OpCodes.Ldloc, tmpB));
                break;
            case MbaNodeKind.Const:
                if (is64)
                    seq.Add(Instruction.Create(OpCodes.Ldc_I8, node.Value));
                else
                    seq.Add(Instruction.CreateLdcI4(unchecked((int)node.Value)));
                break;
            case MbaNodeKind.Not:
                EmitMbaExpr(seq, node.Left!, tmpA, tmpB, is64);
                seq.Add(Instruction.Create(OpCodes.Not));
                break;
            case MbaNodeKind.Shl1:
                EmitMbaExpr(seq, node.Left!, tmpA, tmpB, is64);
                seq.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                seq.Add(Instruction.Create(OpCodes.Shl));
                break;
            case MbaNodeKind.Bin:
                EmitMbaExpr(seq, node.Left!, tmpA, tmpB, is64);
                EmitMbaExpr(seq, node.Right!, tmpA, tmpB, is64);
                seq.Add(Instruction.Create(node.Op switch
                {
                    MbaOp.Add => OpCodes.Add,
                    MbaOp.Sub => OpCodes.Sub,
                    MbaOp.Xor => OpCodes.Xor,
                    MbaOp.And => OpCodes.And,
                    MbaOp.Or => OpCodes.Or,
                    MbaOp.Mul => OpCodes.Mul,
                    _ => throw new ArgumentOutOfRangeException()
                }));
                break;
        }
    }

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

    private static void EmitStatelessEncryptedInt32(
        IList<Instruction> instructions,
        ref int instructionIndex,
        int rawValue,
        in StatelessKeySchedule schedule,
        MethodDef decryptMethod,
        ref int encryptedCount,
        ref int decryptorCallsEmitted)
    {
        var salt = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        var encoded = EncryptStatelessInt32(rawValue, salt, schedule);
        var maskedSalt = salt ^ schedule.IndexXor;

        ObfuscatorHelpers.SetLdcI4(instructions[instructionIndex], encoded);
        instructions.Insert(instructionIndex + 1, Instruction.CreateLdcI4(maskedSalt));
        instructions.Insert(instructionIndex + 2, Instruction.Create(OpCodes.Call, decryptMethod));
        instructionIndex += 2;
        encryptedCount++;
        decryptorCallsEmitted++;
    }

    private static void EmitStatelessEncryptedInt64(
        IList<Instruction> instructions,
        ref int instructionIndex,
        long rawValue,
        in StatelessKeySchedule schedule,
        MethodDef decryptMethod,
        ref int encryptedCount,
        ref int decryptorCallsEmitted)
    {
        var salt = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8));
        var encoded = EncryptStatelessInt64(rawValue, salt, schedule);
        var maskedSalt = salt ^ schedule.IndexXor64;

        var instr = instructions[instructionIndex];
        instr.OpCode = OpCodes.Ldc_I8;
        instr.Operand = encoded;
        instructions.Insert(instructionIndex + 1, Instruction.Create(OpCodes.Ldc_I8, maskedSalt));
        instructions.Insert(instructionIndex + 2, Instruction.Create(OpCodes.Call, decryptMethod));
        instructionIndex += 2;
        encryptedCount++;
        decryptorCallsEmitted++;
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
        ref int encryptedCount,
        ref int decryptorCallsEmitted)
    {
        var index = encryptedConstants.Count;
        encryptedConstants.Add(EncryptConstantBytes(rawBytes, key, algorithm, index, saltSeed));

        ObfuscatorHelpers.SetLdcI4(instructions[instructionIndex], index ^ indexXor);
        instructions.Insert(instructionIndex + 1, Instruction.Create(OpCodes.Call, decryptMethod));
        instructionIndex++;
        encryptedCount++;
        decryptorCallsEmitted++;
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
        private readonly FieldDef _indexXorField;
        private readonly FieldDef[] _roundFields;
        private readonly byte[] _key;
        private readonly StatelessKeySchedule _keySchedule;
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
        private int _decryptorCallsEmitted;
        private int _cctorPrefixCount;
        private int _cctorPrefixLocalCount;
        private bool _initializedAtOrigin;
        private readonly HashSet<MethodDef> _skippedMethods;

        public PendingFallback(
            ModuleDef module,
            PipelineContext context,
            TypeDef decryptorType,
            FieldDef keyField,
            FieldDef indexXorField,
            FieldDef[] roundFields,
            byte[] key,
            StatelessKeySchedule keySchedule,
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
            int decryptorCallsEmitted,
            int cctorPrefixCount,
            int cctorPrefixLocalCount,
            bool initializedAtOrigin,
            HashSet<MethodDef> skippedMethods)
        {
            _module = module;
            _context = context;
            _decryptorType = decryptorType;
            _keyField = keyField;
            _indexXorField = indexXorField;
            _roundFields = roundFields;
            _key = key;
            _keySchedule = keySchedule;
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
            _decryptorCallsEmitted = decryptorCallsEmitted;
            _cctorPrefixCount = cctorPrefixCount;
            _cctorPrefixLocalCount = cctorPrefixLocalCount;
            _initializedAtOrigin = initializedAtOrigin;
            _skippedMethods = skippedMethods;
        }

        public int EncryptDroppedMethods(IEnumerable<MethodDef> droppedMethods, CancellationToken cancellationToken)
        {
            var added = 0;
            var callsBefore = _decryptorCallsEmitted;
            foreach (var method in droppedMethods)
            {
                if (!_skippedMethods.Remove(method) || !method.HasBody)
                    continue;

                added += EncryptMethodConstants(
                    method,
                    _key,
                    _keySchedule,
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
                    ref _decryptorCallsEmitted,
                    _context,
                    cancellationToken);
            }

            if (_decryptorCallsEmitted > callsBefore)
            {
                if (!_initializedAtOrigin &&
                    _context.AntiTamperUnmaskMethod is { } unmaskMethod &&
                    _context.IntegrityBridgeSecret is { Length: 32 } bridgeSecret)
                {
                    var oldCctor = _decryptorType.FindMethod(".cctor");
                    if (oldCctor is not null)
                        _decryptorType.Methods.Remove(oldCctor);
                    var cctor = InitializeDecryptorCctor(
                        _module, _decryptorType, _keyField, _indexXorField, _roundFields,
                        DecryptorIl.MaskKey(_key, bridgeSecret), _keySchedule, _settings.Algorithm,
                        out _cctorPrefixCount, out _cctorPrefixLocalCount);
                    if (!_module.Types.Contains(_decryptorType))
                        RuntimeInjection.AddType(_context, _decryptorType);
                    if (_settings.Algorithm == EncryptionAlgorithm.Aes256)
                    {
                        StoreEncryptedConstants(
                            _module, _decryptorType, _encryptedConstants, _cctorPrefixCount, _cctorPrefixLocalCount);
                    }
                    AntiTamperObfuscator.InjectUnmaskCall(cctor, _keyField, unmaskMethod);
                    _initializedAtOrigin = true;
                }
                else if (_settings.Algorithm == EncryptionAlgorithm.Aes256)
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
                    _initializedAtOrigin = true;
                }
                else
                {
                    if (!_module.Types.Contains(_decryptorType))
                        RuntimeInjection.AddType(_context, _decryptorType);
                    _initializedAtOrigin = true;
                }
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

    private static (uint K0, uint K1, uint K2, uint K3) DeriveRoundKeys32(
        uint salt, ulong r0, ulong r1, ulong r2, ulong r3)
    {
        unchecked
        {
            var st = (ulong)salt ^ r0;
            st = BitOperations.RotateLeft(st, 17) + r1;
            var k0 = (uint)(st ^ (st >> 32));
            st = BitOperations.RotateLeft(st, 29) ^ r2;
            var k1 = (uint)(st ^ (st >> 32));
            st = BitOperations.RotateLeft(st, 13) + r3;
            var k2 = (uint)(st ^ (st >> 32));
            st = BitOperations.RotateLeft(st, 41) ^ r0;
            var k3 = (uint)(st ^ (st >> 32));
            return (k0, k1, k2, k3);
        }
    }

    private static (ulong K0, ulong K1, ulong K2, ulong K3) DeriveRoundKeys64(
        ulong salt, ulong r0, ulong r1, ulong r2, ulong r3)
    {
        unchecked
        {
            var st = salt ^ r0;
            st = BitOperations.RotateLeft(st, 17) + r1;
            var k0 = st ^ r0;
            st = BitOperations.RotateLeft(st, 29) ^ r2;
            var k1 = st + r1;
            st = BitOperations.RotateLeft(st, 13) + r3;
            var k2 = st ^ r2;
            st = BitOperations.RotateLeft(st, 41) ^ r0;
            var k3 = st + r3;
            return (k0, k1, k2, k3);
        }
    }

    private static int EncryptStatelessInt32(int value, int salt, in StatelessKeySchedule schedule)
    {
        var (k0, k1, k2, k3) = DeriveRoundKeys32(
            unchecked((uint)salt), schedule.R0, schedule.R1, schedule.R2, schedule.R3);
        unchecked
        {
            var v = (uint)value;
            v = BitOperations.RotateLeft(v + k0, 7) ^ k1;
            v = BitOperations.RotateLeft(v + k1, 11);
            v ^= v >> 17;
            v ^= k2;
            v = BitOperations.RotateLeft(v + k2, 15);
            v ^= v >> 19;
            v ^= k3;
            v = BitOperations.RotateLeft(v + k3, 5) ^ k0;
            return (int)v;
        }
    }

    private static long EncryptStatelessInt64(long value, long salt, in StatelessKeySchedule schedule)
    {
        var (k0, k1, k2, k3) = DeriveRoundKeys64(
            unchecked((ulong)salt), schedule.R0, schedule.R1, schedule.R2, schedule.R3);
        unchecked
        {
            var v = (ulong)value;
            v = BitOperations.RotateLeft(v + k0, 13) ^ k1;
            v = BitOperations.RotateLeft(v + k1, 23);
            v ^= v >> 33;
            v ^= k2;
            v = BitOperations.RotateLeft(v + k2, 31);
            v ^= v >> 37;
            v ^= k3;
            v = BitOperations.RotateLeft(v + k3, 11) ^ k0;
            return (long)v;
        }
    }

    #endregion

    #region Decryptor Injection

    private static TypeDef CreateDecryptorType(
        ModuleDef module,
        EncryptionAlgorithm algorithm,
        out FieldDef keyField,
        out FieldDef indexXorField,
        out FieldDef[] roundFields)
    {
        // Create internal static class for decryption
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<ConstantDecryptor>",
            module.CorLibTypes.Object.TypeDefOrRef);

        typeDef.Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract;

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

        if (algorithm == EncryptionAlgorithm.Xor)
        {
            // Stateless zero-allocation mode: 4 ulong round keys derived from _k in .cctor,
            // zero _d byte[][] or _cm/_ci/_cl/_cf/_cd cache arrays, zero heap allocations.
            roundFields = new FieldDef[4];
            for (var r = 0; r < 4; r++)
            {
                roundFields[r] = new FieldDefUser(
                    $"_r{r}",
                    new FieldSig(module.CorLibTypes.UInt64),
                    FieldAttributes.Private | FieldAttributes.Static);
                typeDef.Fields.Add(roundFields[r]);
            }

            var decryptInt32 = CreateStatelessDecryptInt32(module, indexXorField, roundFields);
            var decryptInt64 = CreateStatelessDecryptInt64(module, indexXorField, roundFields);
            typeDef.Methods.Add(decryptInt32);
            typeDef.Methods.Add(decryptInt64);
            typeDef.Methods.Add(CreateStatelessDecryptSingle(module, decryptInt32));
            typeDef.Methods.Add(CreateStatelessDecryptDouble(module, decryptInt64));
            return typeDef;
        }

        roundFields = Array.Empty<FieldDef>();

        // Explicit Aes256 mode: keep pre-computed cached _d + _cm/_ci/_cl/_cf/_cd arrays.
        var byteArrayType = new SZArraySig(module.CorLibTypes.Byte);
        var dataField = new FieldDefUser(
            "_d",
            new FieldSig(new SZArraySig(byteArrayType)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(dataField);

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

        var bytesDecrypt = DecryptorIl.CreateAesDecryptBytes(module, "D", MethodAttributes.Private | MethodAttributes.Static);
        typeDef.Methods.Add(bytesDecrypt);

        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptInt32", module.CorLibTypes.Int32, "ToInt32",
            keyField, indexXorField, dataField, intCacheField, maskField, OpCodes.Ldelem_I4, OpCodes.Stelem_I4, bytesDecrypt, passIndex: false));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptInt64", module.CorLibTypes.Int64, "ToInt64",
            keyField, indexXorField, dataField, longCacheField, maskField, OpCodes.Ldelem_I8, OpCodes.Stelem_I8, bytesDecrypt, passIndex: false));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptSingle", module.CorLibTypes.Single, "ToSingle",
            keyField, indexXorField, dataField, floatCacheField, maskField, OpCodes.Ldelem_R4, OpCodes.Stelem_R4, bytesDecrypt, passIndex: false));
        typeDef.Methods.Add(CreateNumericDecryptMethod(
            module, "DecryptDouble", module.CorLibTypes.Double, "ToDouble",
            keyField, indexXorField, dataField, doubleCacheField, maskField, OpCodes.Ldelem_R8, OpCodes.Stelem_R8, bytesDecrypt, passIndex: false));

        return typeDef;
    }

    private static MethodDef InitializeDecryptorCctor(
        ModuleDef module,
        TypeDef typeDef,
        FieldDef keyField,
        FieldDef indexXorField,
        FieldDef[] roundFields,
        byte[] embeddedKey,
        in StatelessKeySchedule keySchedule,
        EncryptionAlgorithm algorithm,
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

        if (algorithm == EncryptionAlgorithm.Xor)
        {
            for (var r = 0; r < 4; r++)
                EmitDeriveUInt64FromKey(cctorBody, keyField, roundFields[r], r * 8);

            // Mask _x using _r0 ^ _r2 derived from the unmasked _k so _x also depends on AntiTamper bridge integrity.
            var encodedX = keySchedule.IndexXor ^ unchecked((int)(keySchedule.R0 ^ keySchedule.R2));
            cctorBody.Instructions.Add(Instruction.CreateLdcI4(encodedX));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, roundFields[0]));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, roundFields[2]));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Xor));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Xor));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stsfld, indexXorField));
        }
        else
        {
            cctorBody.Instructions.Add(Instruction.CreateLdcI4(keySchedule.IndexXor));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Stsfld, indexXorField));
        }

        cctorPrefixCount = cctorBody.Instructions.Count;
        cctorPrefixLocalCount = cctorBody.Variables.Count;
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.UpdateInstructionOffsets();
        typeDef.Methods.Add(cctor);
        return cctor;
    }

    private static void EmitDeriveUInt64FromKey(CilBody body, FieldDef keyField, FieldDef roundField, int baseIndex)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.CreateLdcI4(baseIndex));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U8));
        for (var b = 1; b < 8; b++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
            body.Instructions.Add(Instruction.CreateLdcI4(baseIndex + b));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_U8));
            body.Instructions.Add(Instruction.CreateLdcI4(b * 8));
            body.Instructions.Add(Instruction.Create(OpCodes.Shl));
            body.Instructions.Add(Instruction.Create(OpCodes.Or));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, roundField));
    }

    private static MethodDef CreateStatelessDecryptInt32(
        ModuleDef module,
        FieldDef indexXorField,
        FieldDef[] roundFields)
    {
        var method = new MethodDefUser(
            "DecryptInt32",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodAttributes.Assembly | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var vLocal = new Local(module.CorLibTypes.UInt32);
        var stLocal = new Local(module.CorLibTypes.UInt64);
        var k0Local = new Local(module.CorLibTypes.UInt32);
        var k1Local = new Local(module.CorLibTypes.UInt32);
        var k2Local = new Local(module.CorLibTypes.UInt32);
        var k3Local = new Local(module.CorLibTypes.UInt32);
        foreach (var local in new[] { vLocal, stLocal, k0Local, k1Local, k2Local, k3Local })
            body.Variables.Add(local);

        // st = (ulong)(uint)(maskedSalt ^ _x) ^ _r0
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, indexXorField));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, roundFields[0]));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, stLocal));

        EmitStatelessKeyScheduleIl(body, stLocal, roundFields, is64Bit: false, k0Local, k1Local, k2Local, k3Local);

        // Inverse 4-round ARX decryption on 32-bit block
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vLocal));

        // Round 3 inv: v ^= k0; v = RotR32(v, 5); v -= k3;
        EmitDecryptArxRound(body, vLocal, k0Local, xorshift: 0, rotRight: 5, subKey: k3Local, is64Bit: false);
        // Round 2 inv: v ^= k3; v ^= v >> 19; v = RotR32(v, 15); v -= k2;
        EmitDecryptArxRound(body, vLocal, k3Local, xorshift: 19, rotRight: 15, subKey: k2Local, is64Bit: false);
        // Round 1 inv: v ^= k2; v ^= v >> 17; v = RotR32(v, 11); v -= k1;
        EmitDecryptArxRound(body, vLocal, k2Local, xorshift: 17, rotRight: 11, subKey: k1Local, is64Bit: false);
        // Round 0 inv: v ^= k1; v = RotR32(v, 7); v -= k0;
        EmitDecryptArxRound(body, vLocal, k1Local, xorshift: 0, rotRight: 7, subKey: k0Local, is64Bit: false);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateStatelessDecryptInt64(
        ModuleDef module,
        FieldDef indexXorField,
        FieldDef[] roundFields)
    {
        var method = new MethodDefUser(
            "DecryptInt64",
            MethodSig.CreateStatic(module.CorLibTypes.Int64, module.CorLibTypes.Int64, module.CorLibTypes.Int64),
            MethodAttributes.Assembly | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var vLocal = new Local(module.CorLibTypes.UInt64);
        var stLocal = new Local(module.CorLibTypes.UInt64);
        var k0Local = new Local(module.CorLibTypes.UInt64);
        var k1Local = new Local(module.CorLibTypes.UInt64);
        var k2Local = new Local(module.CorLibTypes.UInt64);
        var k3Local = new Local(module.CorLibTypes.UInt64);
        foreach (var local in new[] { vLocal, stLocal, k0Local, k1Local, k2Local, k3Local })
            body.Variables.Add(local);

        // st = ((ulong)maskedSalt ^ (((ulong)(uint)_x << 32) | (ulong)(uint)_x)) ^ _r0
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, indexXorField));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U8));
        body.Instructions.Add(Instruction.Create(OpCodes.Dup));
        body.Instructions.Add(Instruction.CreateLdcI4(32));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, roundFields[0]));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, stLocal));

        EmitStatelessKeyScheduleIl(body, stLocal, roundFields, is64Bit: true, k0Local, k1Local, k2Local, k3Local);

        // Inverse 4-round ARX decryption on 64-bit block
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vLocal));

        // Round 3 inv: v ^= k0; v = RotR64(v, 11); v -= k3;
        EmitDecryptArxRound(body, vLocal, k0Local, xorshift: 0, rotRight: 11, subKey: k3Local, is64Bit: true);
        // Round 2 inv: v ^= k3; v ^= v >> 37; v = RotR64(v, 31); v -= k2;
        EmitDecryptArxRound(body, vLocal, k3Local, xorshift: 37, rotRight: 31, subKey: k2Local, is64Bit: true);
        // Round 1 inv: v ^= k2; v ^= v >> 33; v = RotR64(v, 23); v -= k1;
        EmitDecryptArxRound(body, vLocal, k2Local, xorshift: 33, rotRight: 23, subKey: k1Local, is64Bit: true);
        // Round 0 inv: v ^= k1; v = RotR64(v, 13); v -= k0;
        EmitDecryptArxRound(body, vLocal, k1Local, xorshift: 0, rotRight: 13, subKey: k0Local, is64Bit: true);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateStatelessDecryptSingle(ModuleDef module, MethodDef decryptInt32)
    {
        var method = new MethodDefUser(
            "DecryptSingle",
            MethodSig.CreateStatic(module.CorLibTypes.Single, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodAttributes.Assembly | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, decryptInt32));
        if (FrameworkReferences.IsModernNet(module))
        {
            var bitConverterRef = FrameworkReferences.Type(module, "System", "BitConverter");
            var int32BitsToSingle = new MemberRefUser(
                module,
                "Int32BitsToSingle",
                MethodSig.CreateStatic(module.CorLibTypes.Single, module.CorLibTypes.Int32),
                bitConverterRef);
            body.Instructions.Add(Instruction.Create(OpCodes.Call, int32BitsToSingle));
        }
        else
        {
            var bitsLocal = new Local(module.CorLibTypes.Int32);
            body.Variables.Add(bitsLocal);
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bitsLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca_S, bitsLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldind_R4));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateStatelessDecryptDouble(ModuleDef module, MethodDef decryptInt64)
    {
        var method = new MethodDefUser(
            "DecryptDouble",
            MethodSig.CreateStatic(module.CorLibTypes.Double, module.CorLibTypes.Int64, module.CorLibTypes.Int64),
            MethodAttributes.Assembly | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var bitConverterRef = FrameworkReferences.Type(module, "System", "BitConverter");
        var int64BitsToDouble = new MemberRefUser(
            module,
            "Int64BitsToDouble",
            MethodSig.CreateStatic(module.CorLibTypes.Double, module.CorLibTypes.Int64),
            bitConverterRef);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, decryptInt64));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, int64BitsToDouble));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        return method;
    }

    private static void EmitStatelessKeyScheduleIl(
        CilBody body,
        Local stLocal,
        FieldDef[] roundFields,
        bool is64Bit,
        Local k0Local,
        Local k1Local,
        Local k2Local,
        Local k3Local)
    {
        var steps = new (int Rot, int StFieldIdx, OpCode StOp, int KeyFieldIdx, OpCode KeyOp, Local OutLocal)[]
        {
            (17, 1, OpCodes.Add, 0, OpCodes.Xor, k0Local),
            (29, 2, OpCodes.Xor, 1, OpCodes.Add, k1Local),
            (13, 3, OpCodes.Add, 2, OpCodes.Xor, k2Local),
            (41, 0, OpCodes.Xor, 3, OpCodes.Add, k3Local)
        };

        foreach (var (rot, stFieldIdx, stOp, keyFieldIdx, keyOp, outLocal) in steps)
        {
            EmitRotateIl(body, stLocal, rot, left: true, bitWidth: 64);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, roundFields[stFieldIdx]));
            body.Instructions.Add(Instruction.Create(stOp));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, stLocal));

            if (is64Bit)
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, roundFields[keyFieldIdx]));
                body.Instructions.Add(Instruction.Create(keyOp));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, outLocal));
            }
            else
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, stLocal));
                body.Instructions.Add(Instruction.CreateLdcI4(32));
                body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
                body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_U4));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, outLocal));
            }
        }
    }

    private static void EmitDecryptArxRound(
        CilBody body, Local vLocal, Local xorKey, int xorshift, int rotRight, Local subKey, bool is64Bit)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, xorKey));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vLocal));

        if (xorshift > 0)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vLocal));
            body.Instructions.Add(Instruction.CreateLdcI4(xorshift));
            body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
            body.Instructions.Add(Instruction.Create(OpCodes.Xor));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vLocal));
        }

        EmitRotateIl(body, vLocal, rotRight, left: false, bitWidth: is64Bit ? 64 : 32);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, vLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, subKey));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, vLocal));
    }

    private static void EmitRotateIl(CilBody body, Local valueLocal, int shift, bool left, int bitWidth)
    {
        var firstOp = left ? OpCodes.Shl : OpCodes.Shr_Un;
        var secondOp = left ? OpCodes.Shr_Un : OpCodes.Shl;

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, valueLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(shift));
        body.Instructions.Add(Instruction.Create(firstOp));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, valueLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(bitWidth - shift));
        body.Instructions.Add(Instruction.Create(secondOp));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, valueLocal));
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
