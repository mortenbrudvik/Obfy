using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Injects opt-in shelf-life/expiration checks (<c>protection.rasp.expirationDateUtc</c>) into
/// assemblies across all runtime profiles (Default, NativeAOT, Unity IL2CPP, Blazor WASM).
/// Uses split 64-bit XOR-masked UTC ticks and pure managed <see cref="DateTime.UtcNow"/> checks
/// with optional clock-rollback detection, pre-expiration warning callback, and application-aware
/// RASP expiration callback.
/// </summary>
public class ShelfLifeObfuscator : IObfuscator
{
    private const int MaxAdditionalUserCallSites = 4;
    private static readonly long RollbackToleranceTicks = TimeSpan.FromHours(24).Ticks;

    private readonly ILogger<ShelfLifeObfuscator> _logger;

    public ShelfLifeObfuscator(ILogger<ShelfLifeObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "ShelfLife";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.ShelfLife;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) =>
        !string.IsNullOrWhiteSpace(settings.Protection.Rasp.ExpirationDateUtc);

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var rasp = context.Settings.Protection.Rasp;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting shelf-life expiration check injection");

        try
        {
            if (!RaspSettings.TryParseExpirationDateUtc(rasp.ExpirationDateUtc, out var expirationUtc))
            {
                return Task.FromResult(ObfuscationResult.Failed(
                    "ShelfLife failed: protection.rasp.expirationDateUtc is not a valid ISO-8601 UTC date or timestamp."));
            }

            var checkClockRollback = rasp.CheckClockRollback;
            if (checkClockRollback && (context.Settings.Reproducible || !string.IsNullOrWhiteSpace(context.Settings.Seed)))
            {
                checkClockRollback = false;
                context.Warnings.Add(
                    "Shelf-life: clock-rollback build timestamp check omitted in reproducible mode so output bytes remain deterministic.");
            }

            var buildUtcTicks = checkClockRollback ? DateTime.UtcNow.Ticks : 0L;
            var expiryUtcTicks = expirationUtc.Ticks;
            var minValidUtcTicks = checkClockRollback
                ? Math.Max(0L, buildUtcTicks - RollbackToleranceTicks)
                : 0L;

            var raspCallback = RaspCallbackResolver.Resolve(module, context, RaspEventKind.Expiration);
            var warningCallback = rasp.ExpirationWarningDays > 0
                ? RaspCallbackResolver.Resolve(module, context, RaspEventKind.ExpirationWarning)
                : null;
            var raspCallbackMethods = RaspCallbackResolver.CollectAllCallbackMethods(module, context);

            var shelfLifeType = InjectShelfLifeType(
                module,
                expiryUtcTicks,
                minValidUtcTicks,
                checkClockRollback,
                rasp.ExpirationWarningDays,
                rasp.SuppressDefaultAction,
                raspCallback,
                warningCallback);
            RuntimeInjection.Register(context, shelfLifeType);

            var checkMethod = shelfLifeType.FindMethod("Check")
                ?? throw new InvalidOperationException("Shelf-life check method was not injected.");

            if (rasp.CheckExpirationAtModuleInitializer)
            {
                RuntimeInjection.AppendHelperModuleInitializerCall(context, module, checkMethod);
                stats.ProtectionsApplied++;
            }

            if (rasp.CheckExpirationAtEntryPoint && module.EntryPoint is not null &&
                !raspCallbackMethods.Contains(module.EntryPoint) &&
                InjectCheckCall(module.EntryPoint, checkMethod))
            {
                stats.ProtectionsApplied++;
            }

            // Distribute additional call sites across non-trivial user methods so patching a single
            // entry call site does not trivially bypass expiration.
            var skipNativeOffload = NativeOffloadObfuscator.SelectEligibleSet(context);
            var candidates = new List<MethodDef>();
            foreach (var type in module.GetTypes())
            {
                if (type == shelfLifeType || RuntimeInjection.IsInjectedHelper(context, type))
                    continue;
                if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                    continue;

                foreach (var method in type.Methods)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (method == module.EntryPoint)
                        continue;
                    if (method.IsStaticConstructor && type.IsGlobalModuleType)
                        continue;
                    if (skipNativeOffload.Contains(method))
                        continue;
                    if (raspCallbackMethods.Contains(method))
                        continue;
                    if (!AntiDebugObfuscator.QualifiesForDebuggerCheck(method))
                        continue;
                    if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                        continue;

                    candidates.Add(method);
                }
            }

            var extraInjected = 0;
            foreach (var method in candidates
                         .OrderByDescending(static m => m.Body.Instructions.Count)
                         .ThenBy(static m => m.MDToken.Raw)
                         .ThenBy(static m => m.FullName, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (extraInjected >= MaxAdditionalUserCallSites)
                    break;
                if (InjectCheckCall(method, checkMethod))
                {
                    stats.ProtectionsApplied++;
                    extraInjected++;
                }
            }

            if (stats.ProtectionsApplied == 0)
            {
                const string warning =
                    "Shelf-life: expiration helper was injected but no call sites were enabled or eligible.";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
            }

            _logger.LogInformation("Applied {Count} shelf-life expiration checks", stats.ProtectionsApplied);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Shelf-life injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Shelf-life injection failed: {ex.Message}", ex));
        }
    }

    private static TypeDef InjectShelfLifeType(
        ModuleDef module,
        long expiryUtcTicks,
        long minValidUtcTicks,
        bool checkClockRollback,
        int warningDays,
        bool suppressDefaultAction,
        ResolvedRaspCallback? raspCallback,
        ResolvedRaspCallback? warningCallback)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<ShelfLife>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        var stringEmitter = new InlineStringEmitter(module, typeDef);
        var decodeExpiredMsg = stringEmitter.Emit("Application evaluation period has expired.");

        MethodDef? raspInvoker = null;
        if (raspCallback is not null)
        {
            raspInvoker = RaspCallbackResolver.CreateViolationInvokerMethod(
                module,
                typeDef,
                stringEmitter,
                raspCallback,
                eventCode: (int)RaspEventKind.Expiration,
                reasonText: "expired",
                suppressDefaultAction: suppressDefaultAction,
                methodName: "<raspExpire>");
        }

        MethodDef? warningInvoker = null;
        if (warningCallback is not null && warningDays > 0)
        {
            warningInvoker = RaspCallbackResolver.CreateWarningInvokerMethod(
                module,
                typeDef,
                warningCallback,
                methodName: "<raspWarn>");
        }

        var checkMethod = CreateCheckMethod(
            module,
            expiryUtcTicks,
            minValidUtcTicks,
            checkClockRollback,
            warningDays,
            decodeExpiredMsg,
            raspInvoker,
            warningInvoker);
        typeDef.Methods.Add(checkMethod);

        module.Types.Add(typeDef);
        return typeDef;
    }

    private static MethodDef CreateCheckMethod(
        ModuleDef module,
        long expiryUtcTicks,
        long minValidUtcTicks,
        bool checkClockRollback,
        int warningDays,
        MethodDef decodeExpiredMsg,
        MethodDef? raspInvoker,
        MethodDef? warningInvoker)
    {
        var method = new MethodDefUser(
            "Check",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true, MaxStack = 8 };
        method.Body = body;

        var dateTimeRef = FrameworkReferences.Type(module, "System", "DateTime");
        var dateTimeSig = new ValueTypeSig(dateTimeRef);
        var dtLocal = new Local(dateTimeSig);
        var nowTicksLocal = new Local(module.CorLibTypes.Int64);
        body.Variables.Add(dtLocal);
        body.Variables.Add(nowTicksLocal);

        var getUtcNow = new MemberRefUser(
            module,
            "get_UtcNow",
            MethodSig.CreateStatic(dateTimeSig),
            dateTimeRef);
        var getTicks = new MemberRefUser(
            module,
            "get_Ticks",
            MethodSig.CreateInstance(module.CorLibTypes.Int64),
            dateTimeRef);

        var invalidOpExType = FrameworkReferences.Type(module, "System", "InvalidOperationException");
        var invalidOpExCtor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String),
            invalidOpExType);

        var retLabel = Instruction.Create(OpCodes.Ret);
        var expiredLabel = Instruction.Create(OpCodes.Nop);

        // long nowTicks = DateTime.UtcNow.Ticks;
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getUtcNow));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, dtLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, dtLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getTicks));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nowTicksLocal));

        // if (nowTicks >= expiryUtcTicks) goto expiredLabel;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nowTicksLocal));
        InlineStringEmitter.EmitSplitInt64(body, expiryUtcTicks);
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, expiredLabel));

        // Optional clock-rollback guard: if (nowTicks < minValidUtcTicks) goto expiredLabel;
        if (checkClockRollback && minValidUtcTicks > 0L)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nowTicksLocal));
            InlineStringEmitter.EmitSplitInt64(body, minValidUtcTicks);
            body.Instructions.Add(Instruction.Create(OpCodes.Blt, expiredLabel));
        }

        // Optional pre-expiration warning window: if (nowTicks >= warningStartTicks) warningInvoker(daysRemaining);
        if (warningInvoker is not null && warningDays > 0)
        {
            var warningStartTicks = Math.Max(0L, expiryUtcTicks - TimeSpan.FromDays(warningDays).Ticks);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nowTicksLocal));
            InlineStringEmitter.EmitSplitInt64(body, warningStartTicks);
            body.Instructions.Add(Instruction.Create(OpCodes.Blt, retLabel));

            InlineStringEmitter.EmitSplitInt64(body, expiryUtcTicks);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nowTicksLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Sub));
            InlineStringEmitter.EmitSplitInt64(body, TimeSpan.TicksPerDay);
            body.Instructions.Add(Instruction.Create(OpCodes.Div));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, warningInvoker));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Br, retLabel));

        // Expiration handler: invoke RASP callback (if any), then throw InvalidOperationException unless suppressed.
        body.Instructions.Add(expiredLabel);
        if (raspInvoker is not null)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Call, raspInvoker));
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, retLabel));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Call, decodeExpiredMsg));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, invalidOpExCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        body.Instructions.Add(retLabel);
        body.UpdateInstructionOffsets();
        return method;
    }

    private static bool InjectCheckCall(MethodDef method, MethodDef checkMethod)
    {
        if (!method.HasBody || method.IsPinvokeImpl || method.IsAbstract)
            return false;

        var body = method.Body;
        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return false;

        if (instructions.Any(i => i.OpCode == OpCodes.Call && ReferenceEquals(i.Operand, checkMethod)))
            return false;

        instructions.Insert(0, Instruction.Create(OpCodes.Call, checkMethod));
        body.UpdateInstructionOffsets();
        return true;
    }
}
