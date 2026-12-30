using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Utilities;

/// <summary>
/// RASP check event categories matching <c>Obfy.Attributes.ObfyRaspEvent</c>.
/// </summary>
internal enum RaspEventKind
{
    Debug = 1,
    Tamper = 2,
    Expiration = 3,
    ExpirationWarning = 4,
    LicenseInvalid = 5
}

internal enum RaspCallbackArgKind
{
    None,
    Int32,
    String
}

internal sealed record ResolvedRaspCallback(
    MethodDef Method,
    RaspCallbackArgKind ArgKind,
    bool ReturnsBool);

/// <summary>
/// Resolves application-defined static RASP callback methods from <see cref="RaspSettings"/> or
/// <c>[ObfyRaspCallback]</c> attributes and emits reflection-free, re-entrancy-safe IL invoker helpers
/// compatible with all runtime profiles (Default, NativeAOT, Unity IL2CPP, Blazor WASM).
/// </summary>
internal static class RaspCallbackResolver
{
    private const string RaspCallbackAttributeFullName = "Obfy.Attributes.ObfyRaspCallbackAttribute";

    private const int FlagDebug = 1 << 0;
    private const int FlagTamper = 1 << 1;
    private const int FlagExpiration = 1 << 2;
    private const int FlagExpirationWarning = 1 << 3;
    private const int FlagLicenseInvalid = 1 << 4;
    private const int FlagAllDefault = FlagDebug | FlagTamper | FlagExpiration | FlagLicenseInvalid;

    /// <summary>
    /// Resolves the RASP callback for <paramref name="eventKind"/>, preferring explicit config over
    /// <c>[ObfyRaspCallback]</c> attributes. Emits a warning into <see cref="PipelineContext.Warnings"/>
    /// when a configured callback cannot be located or has an unsupported signature.
    /// </summary>
    public static ResolvedRaspCallback? Resolve(
        ModuleDef module,
        PipelineContext context,
        RaspEventKind eventKind,
        bool emitWarnings = true)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(context);

        var rasp = context.Settings.Protection.Rasp;
        var configured = eventKind switch
        {
            RaspEventKind.Debug => rasp.DebugCallback,
            RaspEventKind.Tamper => rasp.TamperCallback,
            RaspEventKind.Expiration => rasp.ExpirationCallback,
            RaspEventKind.ExpirationWarning => rasp.ExpirationWarningCallback,
            RaspEventKind.LicenseInvalid => context.Settings.Licensing.InvalidCallback,
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var trimmed = configured.Trim();
            var match = FindMethodByName(module, context, trimmed);
            if (match is null)
            {
                if (emitWarnings)
                {
                    context.Warnings.Add(
                        $"RASP {eventKind}: configured callback '{trimmed}' was not found in module '{module.Name}'; falling back to default action.");
                }

                return null;
            }

            if (!TryBindSignature(match, eventKind, out var resolved, out var reason))
            {
                if (emitWarnings)
                {
                    context.Warnings.Add(
                        $"RASP {eventKind}: configured callback '{match.FullName}' has an unsupported signature ({reason}); falling back to default action.");
                }

                return null;
            }

            return resolved;
        }

        var flag = EventFlag(eventKind);
        foreach (var type in module.GetTypes())
        {
            if (RuntimeInjection.IsInjectedHelper(context, type))
                continue;

            foreach (var method in type.Methods)
            {
                if (!HasMatchingRaspAttribute(method, flag))
                    continue;

                if (!TryBindSignature(method, eventKind, out var resolved, out var reason))
                {
                    if (emitWarnings)
                    {
                        context.Warnings.Add(
                            $"RASP {eventKind}: [ObfyRaspCallback] method '{method.FullName}' has an unsupported signature ({reason}); ignoring.");
                    }

                    continue;
                }

                return resolved;
            }
        }

        return null;
    }

    /// <summary>
    /// Collects every resolved RASP callback method across all event kinds so protection passes can
    /// avoid instrumenting callback methods themselves (preventing recursive check invocation).
    /// </summary>
    public static HashSet<MethodDef> CollectAllCallbackMethods(ModuleDef module, PipelineContext context)
    {
        var set = new HashSet<MethodDef>();
        foreach (var kind in new[] { RaspEventKind.Debug, RaspEventKind.Tamper, RaspEventKind.Expiration, RaspEventKind.ExpirationWarning, RaspEventKind.LicenseInvalid })
        {
            var resolved = Resolve(module, context, kind, emitWarnings: false);
            if (resolved is not null)
                set.Add(resolved.Method);
        }

        return set;
    }

    /// <summary>
    /// Emits a private static <c>bool &lt;name&gt;()</c> helper on <paramref name="ownerType"/> that
    /// invokes <paramref name="callback"/> under a static <see cref="System.Threading.Interlocked"/>
    /// re-entrancy guard and returns <see langword="true"/> when the caller should suppress default
    /// termination/exception handling.
    /// </summary>
    public static MethodDef CreateViolationInvokerMethod(
        ModuleDef module,
        TypeDef ownerType,
        InlineStringEmitter stringEmitter,
        ResolvedRaspCallback callback,
        int eventCode,
        string reasonText,
        bool suppressDefaultAction,
        string methodName = "<raspInvoke>")
    {
        var inCbField = new FieldDefUser(
            "_inCb",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        ownerType.Fields.Add(inCbField);

        var method = new MethodDefUser(
            methodName,
            MethodSig.CreateStatic(module.CorLibTypes.Boolean),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true, MaxStack = 4 };
        method.Body = body;

        var handledLocal = new Local(module.CorLibTypes.Boolean);
        body.Variables.Add(handledLocal);

        var interlockedType = FrameworkReferences.Type(module, "System.Threading", "Interlocked");
        var compareExchange = new MemberRefUser(
            module,
            "CompareExchange",
            MethodSig.CreateStatic(
                module.CorLibTypes.Int32,
                new ByRefSig(module.CorLibTypes.Int32),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            interlockedType);

        var enterTry = Instruction.Create(OpCodes.Nop);
        var finallyStart = Instruction.Create(OpCodes.Ldc_I4_0);
        var afterTry = Instruction.Create(OpCodes.Ldloc, handledLocal);

        // If already inside callback on any thread, suppress re-entrant fault to avoid recursion.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsflda, inCbField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, compareExchange));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, enterTry));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(enterTry);
        switch (callback.ArgKind)
        {
            case RaspCallbackArgKind.Int32:
                InlineStringEmitter.EmitSplitInt32(body, eventCode);
                break;
            case RaspCallbackArgKind.String:
                body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit(reasonText)));
                break;
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Call, callback.Method));
        if (callback.ReturnsBool)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, handledLocal));
        }
        else
        {
            body.Instructions.Add(suppressDefaultAction
                ? Instruction.Create(OpCodes.Ldc_I4_1)
                : Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, handledLocal));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, inCbField));
        body.Instructions.Add(Instruction.Create(OpCodes.Endfinally));

        body.Instructions.Add(afterTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = enterTry,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = afterTry
        });

        body.UpdateInstructionOffsets();
        ownerType.Methods.Add(method);
        return method;
    }

    /// <summary>
    /// Emits a private static <c>void &lt;name&gt;(int daysRemaining)</c> helper on
    /// <paramref name="ownerType"/> that fires <paramref name="callback"/> at most once per process.
    /// </summary>
    public static MethodDef CreateWarningInvokerMethod(
        ModuleDef module,
        TypeDef ownerType,
        ResolvedRaspCallback callback,
        string methodName = "<raspWarn>")
    {
        var warnedField = new FieldDefUser(
            "_warned",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        ownerType.Fields.Add(warnedField);

        var method = new MethodDefUser(
            methodName,
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Int32),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = false, MaxStack = 4 };
        method.Body = body;

        var interlockedType = FrameworkReferences.Type(module, "System.Threading", "Interlocked");
        var compareExchange = new MemberRefUser(
            module,
            "CompareExchange",
            MethodSig.CreateStatic(
                module.CorLibTypes.Int32,
                new ByRefSig(module.CorLibTypes.Int32),
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            interlockedType);

        var invokeLabel = Instruction.Create(OpCodes.Nop);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsflda, warnedField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, compareExchange));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, invokeLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(invokeLabel);
        if (callback.ArgKind == RaspCallbackArgKind.Int32)
            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));

        body.Instructions.Add(Instruction.Create(OpCodes.Call, callback.Method));
        if (callback.ReturnsBool)
            body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        ownerType.Methods.Add(method);
        return method;
    }

    private static int EventFlag(RaspEventKind kind) => kind switch
    {
        RaspEventKind.Debug => FlagDebug,
        RaspEventKind.Tamper => FlagTamper,
        RaspEventKind.Expiration => FlagExpiration,
        RaspEventKind.ExpirationWarning => FlagExpirationWarning,
        RaspEventKind.LicenseInvalid => FlagLicenseInvalid,
        _ => 0
    };

    private static MethodDef? FindMethodByName(ModuleDef module, PipelineContext context, string spec)
    {
        MethodDef? exactMatch = null;
        MethodDef? shortMatch = null;
        var shortMatchCount = 0;

        foreach (var type in module.GetTypes())
        {
            if (RuntimeInjection.IsInjectedHelper(context, type))
                continue;

            var fullTypeName = type.FullName;
            var shortTypeName = type.Name?.String ?? string.Empty;

            foreach (var method in type.Methods)
            {
                var methodName = method.Name?.String ?? string.Empty;
                if (string.Equals(method.FullName, spec, StringComparison.Ordinal) ||
                    string.Equals($"{fullTypeName}.{methodName}", spec, StringComparison.Ordinal) ||
                    string.Equals($"{fullTypeName}::{methodName}", spec, StringComparison.Ordinal))
                {
                    exactMatch = method;
                    break;
                }

                if (string.Equals($"{shortTypeName}.{methodName}", spec, StringComparison.Ordinal) ||
                    string.Equals($"{shortTypeName}::{methodName}", spec, StringComparison.Ordinal))
                {
                    shortMatch = method;
                    shortMatchCount++;
                }
            }

            if (exactMatch is not null)
                return exactMatch;
        }

        return shortMatchCount == 1 ? shortMatch : null;
    }

    private static bool HasMatchingRaspAttribute(MethodDef method, int requiredFlag)
    {
        if (!method.HasCustomAttributes)
            return false;

        foreach (var attr in method.CustomAttributes)
        {
            if (!string.Equals(attr.TypeFullName, RaspCallbackAttributeFullName, StringComparison.Ordinal))
                continue;

            var flags = FlagAllDefault;
            if (attr.ConstructorArguments.Count == 1 && attr.ConstructorArguments[0].Value is int rawFlags)
                flags = rawFlags;

            if ((flags & requiredFlag) != 0)
                return true;
        }

        return false;
    }

    private static bool TryBindSignature(
        MethodDef method,
        RaspEventKind eventKind,
        out ResolvedRaspCallback? resolved,
        out string reason)
    {
        resolved = null;
        reason = string.Empty;

        if (!method.IsStatic)
        {
            reason = "callback must be static";
            return false;
        }

        if (method.HasGenericParameters || method.DeclaringType?.HasGenericParameters == true)
        {
            reason = "generic callbacks are not supported";
            return false;
        }

        var sig = method.MethodSig;
        if (sig is null)
        {
            reason = "missing method signature";
            return false;
        }

        var retElement = sig.RetType.RemovePinnedAndModifiers().ElementType;
        var returnsBool = retElement == ElementType.Boolean;
        if (eventKind == RaspEventKind.ExpirationWarning)
        {
            if (retElement != ElementType.Void)
            {
                reason = "expiration warning callback must return void";
                return false;
            }
        }
        else if (retElement != ElementType.Void && !returnsBool)
        {
            reason = "callback must return void or bool";
            return false;
        }

        var paramCount = sig.Params.Count;
        if (paramCount == 0)
        {
            resolved = new ResolvedRaspCallback(method, RaspCallbackArgKind.None, returnsBool);
            return true;
        }

        if (paramCount == 1)
        {
            var pType = sig.Params[0].RemovePinnedAndModifiers().ElementType;
            if (pType == ElementType.I4)
            {
                resolved = new ResolvedRaspCallback(method, RaspCallbackArgKind.Int32, returnsBool);
                return true;
            }

            if (pType == ElementType.String && eventKind != RaspEventKind.ExpirationWarning)
            {
                resolved = new ResolvedRaspCallback(method, RaspCallbackArgKind.String, returnsBool);
                return true;
            }
        }

        reason = eventKind == RaspEventKind.ExpirationWarning
            ? "supported signatures: void() or void(int daysRemaining)"
            : "supported signatures: void/bool (), void/bool (int), or void/bool (string)";
        return false;
    }
}
