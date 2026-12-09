using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Injects anti-debugging protection into assemblies.
/// NativeAOT, Unity IL2CPP, and Blazor WASM omit kernel32 P/Invoke
/// (<c>IsDebuggerPresent</c> / <c>CheckRemoteDebuggerPresent</c>) and keep managed
/// <c>Debugger.IsAttached</c> / <c>IsLogging</c> / TickCount checks only.
/// </summary>
public class AntiDebugObfuscator : IObfuscator
{
    private enum FailKind { Exit = 0, FailFast = 1, Throw = 2 }

    private readonly ILogger<AntiDebugObfuscator> _logger;

    public AntiDebugObfuscator(ILogger<AntiDebugObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "AntiDebug";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.AntiDebug;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.Protection.AntiDebug;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.Protection;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting anti-debug protection injection");

        try
        {
            if (settings.AntiDebug)
            {
                var emitKernel32Checks = RuntimeProfileGating.AllowsKernel32PInvoke(context.Settings.RuntimeProfile);
                if (!emitKernel32Checks)
                {
                    var warning =
                        $"Anti-debug: kernel32 P/Invoke checks omitted for {RuntimeProfileGating.Describe(context.Settings.RuntimeProfile)}; " +
                        "managed Debugger and TickCount checks still run.";
                    context.Warnings.Add(warning);
                    _logger.LogWarning("{Warning}", warning);
                }
                else
                {
                    const string windowsWarning =
                        "Anti-debug kernel32 checks (IsDebuggerPresent / CheckRemoteDebuggerPresent) are Windows-only. " +
                        "On non-Windows they are swallowed; managed Debugger and TickCount checks still run.";
                    context.Warnings.Add(windowsWarning);
                    _logger.LogWarning("{Warning}", windowsWarning);
                }

                var antiDebugType = InjectAntiDebugType(module, emitKernel32Checks);
                RuntimeInjection.Register(context, antiDebugType);

                var checkMethod = antiDebugType.FindMethod("Check")
                    ?? throw new InvalidOperationException("Anti-debug check method was not injected.");
                RuntimeInjection.AppendHelperModuleInitializerCall(context, module, checkMethod);
                stats.ProtectionsApplied++;

                foreach (var type in module.GetTypes())
                {
                    if (type == antiDebugType || RuntimeInjection.IsInjectedHelper(context, type))
                        continue;
                    if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                        continue;

                    foreach (var method in type.Methods)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                            continue;
                        if (InjectDebuggerCheck(method, antiDebugType))
                            stats.ProtectionsApplied++;
                    }
                }

                if (stats.ProtectionsApplied == 0)
                {
                    const string warning =
                        "Anti-debug: runtime type was injected but no method body could be instrumented (all P/Invoke/abstract/empty).";
                    context.Warnings.Add(warning);
                    _logger.LogWarning("{Warning}", warning);
                }
            }

            _logger.LogInformation("Applied {Count} anti-debug protections", stats.ProtectionsApplied);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Anti-debug injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Anti-debug injection failed: {ex.Message}", ex));
        }
    }

    private TypeDef InjectAntiDebugType(ModuleDef module, bool emitKernel32Checks)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<AntiDebug>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        FieldDef? nativeProbeField = null;
        MethodDef? isDebuggerPresent = null;
        MethodDef? getCurrentProcess = null;
        MethodDef? checkRemote = null;
        if (emitKernel32Checks)
        {
            nativeProbeField = new FieldDefUser(
                "_nativeProbe",
                new FieldSig(module.CorLibTypes.Int32),
                FieldAttributes.Private | FieldAttributes.Static);
            typeDef.Fields.Add(nativeProbeField);

            isDebuggerPresent = CreateKernel32PInvoke(
                module, "IsDebuggerPresent", MethodSig.CreateStatic(module.CorLibTypes.Boolean));
            getCurrentProcess = CreateKernel32PInvoke(
                module, "GetCurrentProcess", MethodSig.CreateStatic(module.CorLibTypes.IntPtr));
            checkRemote = CreateKernel32PInvoke(
                module, "CheckRemoteDebuggerPresent",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Boolean,
                    module.CorLibTypes.IntPtr,
                    new ByRefSig(module.CorLibTypes.Boolean)));

            typeDef.Methods.Add(isDebuggerPresent);
            typeDef.Methods.Add(getCurrentProcess);
            typeDef.Methods.Add(checkRemote);
        }

        var checkMethod = CreateCheckDebuggerMethod(
            module, nativeProbeField, isDebuggerPresent, getCurrentProcess, checkRemote);
        typeDef.Methods.Add(checkMethod);

        module.Types.Add(typeDef);

        return typeDef;
    }

    private static MethodDef CreateKernel32PInvoke(ModuleDef module, string name, MethodSig sig)
    {
        return new MethodDefUser(
            name,
            sig,
            MethodImplAttributes.PreserveSig,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PinvokeImpl)
        {
            ImplMap = new ImplMapUser(
                new ModuleRefUser(module, "kernel32"),
                name,
                PInvokeAttributes.SupportsLastError | PInvokeAttributes.CallConvWinapi | PInvokeAttributes.NoMangle)
        };
    }

    private MethodDef CreateCheckDebuggerMethod(
        ModuleDef module,
        FieldDef? nativeProbeField,
        MethodDef? isDebuggerPresent,
        MethodDef? getCurrentProcess,
        MethodDef? checkRemote)
    {
        var method = new MethodDefUser(
            "Check",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var remoteLocal = new Local(module.CorLibTypes.Boolean);
        var tickLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(remoteLocal);
        body.Variables.Add(tickLocal);

        var debuggerType = FrameworkReferences.Type(module, "System.Diagnostics", "Debugger");
        var isAttachedGetter = new MemberRefUser(
            module, "get_IsAttached",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean), debuggerType);
        var isLogging = new MemberRefUser(
            module, "IsLogging",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean), debuggerType);
        var env = FrameworkReferences.Type(module, "System", "Environment");
        var getTickCount = new MemberRefUser(
            module, "get_TickCount",
            MethodSig.CreateStatic(module.CorLibTypes.Int32), env);
        var dllNotFound = FrameworkReferences.Type(module, "System", "DllNotFoundException");
        var entryNotFound = FrameworkReferences.Type(module, "System", "EntryPointNotFoundException");

        var afterAttached = Instruction.Create(OpCodes.Nop);
        var nextFail = FailKind.Exit;
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isAttachedGetter));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterAttached));
        EmitFail(body, module, ref nextFail);
        body.Instructions.Add(afterAttached);

        var afterLogging = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isLogging));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterLogging));
        EmitFail(body, module, ref nextFail);
        body.Instructions.Add(afterLogging);

        var afterTry = Instruction.Create(OpCodes.Call, getTickCount);
        if (nativeProbeField != null && isDebuggerPresent != null && getCurrentProcess != null && checkRemote != null)
        {
            var tryStart = Instruction.Create(OpCodes.Call, isDebuggerPresent);
            var afterPresent = Instruction.Create(OpCodes.Call, getCurrentProcess);
            var afterRemote = Instruction.Create(OpCodes.Nop);
            var catchDll = Instruction.Create(OpCodes.Pop);
            var catchEntry = Instruction.Create(OpCodes.Pop);

            // Avoid per-call DllNotFoundException storms on Linux/macOS once native P/Invoke fails.
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, nativeProbeField));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Blt, afterTry));

            body.Instructions.Add(tryStart);
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterPresent));
            EmitFail(body, module, ref nextFail);

            body.Instructions.Add(afterPresent);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, remoteLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, remoteLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, checkRemote));
            var afterProtectOk = Instruction.Create(OpCodes.Ldloc, remoteLocal);
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterRemote));
            body.Instructions.Add(afterProtectOk);
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterRemote));
            EmitFail(body, module, ref nextFail);
            body.Instructions.Add(afterRemote);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, nativeProbeField));
            body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

            body.Instructions.Add(catchDll);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, nativeProbeField));
            body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));
            body.Instructions.Add(catchEntry);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, nativeProbeField));
            body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

            body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
            {
                TryStart = tryStart,
                TryEnd = catchDll,
                HandlerStart = catchDll,
                HandlerEnd = catchEntry,
                CatchType = dllNotFound
            });
            body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
            {
                TryStart = tryStart,
                TryEnd = catchDll,
                HandlerStart = catchEntry,
                HandlerEnd = afterTry,
                CatchType = entryNotFound
            });
        }

        // Tick reads stay as noise. A gap above one second must not terminate the process.
        body.Instructions.Add(afterTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tickLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tickLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0x5A5A));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getTickCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static void EmitFail(CilBody body, ModuleDef module, ref FailKind nextFail)
    {
        var environmentType = FrameworkReferences.Type(module, "System", "Environment");
        switch (nextFail)
        {
            case FailKind.Exit:
                var exit = new MemberRefUser(
                    module, "Exit",
                    MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Int32),
                    environmentType);
                body.Instructions.Add(Instruction.CreateLdcI4(1));
                body.Instructions.Add(Instruction.Create(OpCodes.Call, exit));
                break;
            case FailKind.FailFast:
                var failFast = new MemberRefUser(
                    module, "FailFast",
                    MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.String),
                    environmentType);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, ""));
                body.Instructions.Add(Instruction.Create(OpCodes.Call, failFast));
                break;
            default:
                var exType = FrameworkReferences.Type(module, "System", "Exception");
                var ctor = new MemberRefUser(
                    module, ".ctor",
                    MethodSig.CreateInstance(module.CorLibTypes.Void),
                    exType);
                body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
                body.Instructions.Add(Instruction.Create(OpCodes.Throw));
                break;
        }

        nextFail = (FailKind)(((int)nextFail + 1) % 3);
    }

    private static bool InjectDebuggerCheck(MethodDef method, TypeDef antiDebugType)
    {
        if (!method.HasBody || method.IsPinvokeImpl || method.IsAbstract)
            return false;

        var checkMethod = antiDebugType.FindMethod("Check");
        if (checkMethod == null || method == checkMethod)
            return false;

        var body = method.Body;
        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return false;

        if (instructions.Any(i =>
                i.OpCode == OpCodes.Call && i.Operand is IMethod called &&
                (called == checkMethod || called.Name == "Check" && called.DeclaringType == antiDebugType)))
        {
            return false;
        }

        // Insert at the very start: a leading prefix (volatile./unaligned./constrained./tail.) binds to the
        // instruction right after it, so the call must land before the prefix, never between the two.
        instructions.Insert(0, Instruction.Create(OpCodes.Call, checkMethod));
        body.UpdateInstructionOffsets();
        return true;
    }
}
