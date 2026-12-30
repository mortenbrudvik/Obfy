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
                var emitNativeChecks = RuntimeProfileGating.AllowsKernel32PInvoke(context.Settings.RuntimeProfile);
                if (!emitNativeChecks)
                {
                    var warning =
                        $"Anti-debug: native P/Invoke checks omitted for {RuntimeProfileGating.Describe(context.Settings.RuntimeProfile)}; " +
                        "managed Debugger and TickCount checks still run.";
                    context.Warnings.Add(warning);
                    _logger.LogWarning("{Warning}", warning);
                }
                else
                {
                    const string windowsWarning =
                        "Anti-debug Windows native checks (kernel32 IsDebuggerPresent / CheckRemoteDebuggerPresent, " +
                        "ntdll NtQueryInformationProcess) are gated on PlatformID.Win32NT; Unix /proc/self/status " +
                        "TracerPid, macOS sysctl P_TRACED, managed Debugger, profiler/startup-hook env, and TickCount checks run cross-platform.";
                    context.Warnings.Add(windowsWarning);
                    _logger.LogWarning("{Warning}", windowsWarning);
                }

                var raspCallback = RaspCallbackResolver.Resolve(module, context, RaspEventKind.Debug);
                var raspCallbackMethods = RaspCallbackResolver.CollectAllCallbackMethods(module, context);

                var antiDebugType = InjectAntiDebugType(
                    module,
                    emitNativeChecks,
                    settings.AntiDebugStealth,
                    settings.Rasp.EnableMobileRasp,
                    raspCallback,
                    settings.Rasp.SuppressDefaultAction);
                RuntimeInjection.Register(context, antiDebugType);

                var checkMethod = antiDebugType.FindMethod("Check")
                    ?? throw new InvalidOperationException("Anti-debug check method was not injected.");
                RuntimeInjection.AppendHelperModuleInitializerCall(context, module, checkMethod);
                stats.ProtectionsApplied++;

                var entryPoint = module.EntryPoint;
                var entryPointAllowed = false;
                var eligibleMethods = new List<MethodDef>();
                var skipNativeOffload = NativeOffloadObfuscator.SelectEligibleSet(context);

                foreach (var type in module.GetTypes())
                {
                    if (type == antiDebugType || RuntimeInjection.IsInjectedHelper(context, type))
                        continue;
                    if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                        continue;

                    foreach (var method in type.Methods)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!IsEligibleMethodBody(method))
                            continue;
                        if (method.IsStaticConstructor && type.IsGlobalModuleType)
                            continue;
                        if (skipNativeOffload.Contains(method))
                            continue;
                        if (raspCallbackMethods.Contains(method))
                            continue;
                        if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                            continue;

                        if (method == entryPoint)
                        {
                            entryPointAllowed = true;
                            continue;
                        }

                        eligibleMethods.Add(method);
                    }
                }

                var userInstrumentedCount = 0;
                if (entryPointAllowed && entryPoint != null && InjectDebuggerCheck(entryPoint, antiDebugType))
                {
                    stats.ProtectionsApplied++;
                    userInstrumentedCount++;
                }

                var deferredMethods = new List<MethodDef>();
                foreach (var method in eligibleMethods)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (QualifiesForDebuggerCheck(method))
                    {
                        if (InjectDebuggerCheck(method, antiDebugType))
                        {
                            stats.ProtectionsApplied++;
                            userInstrumentedCount++;
                        }
                    }
                    else
                    {
                        deferredMethods.Add(method);
                    }
                }

                // Minimum-coverage fallback so tiny assemblies/libraries still retain >= 2 user call sites.
                const int minimumUserCallSites = 2;
                if (userInstrumentedCount < minimumUserCallSites && deferredMethods.Count > 0)
                {
                    foreach (var method in deferredMethods
                                 .OrderByDescending(static m => m.Body.Instructions.Count)
                                 .ThenBy(static m => m.MDToken.Raw)
                                 .ThenBy(static m => m.FullName, StringComparer.Ordinal))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (userInstrumentedCount >= minimumUserCallSites)
                            break;
                        if (InjectDebuggerCheck(method, antiDebugType))
                        {
                            stats.ProtectionsApplied++;
                            userInstrumentedCount++;
                        }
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

    private TypeDef InjectAntiDebugType(
        ModuleDef module,
        bool emitNativeChecks,
        bool antiDebugStealth,
        bool enableMobileRasp,
        ResolvedRaspCallback? raspCallback,
        bool suppressDefaultAction)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<AntiDebug>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        var lastDeepCheckField = new FieldDefUser(
            "_lastDeepCheck",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(lastDeepCheckField);

        var deepCheckedField = new FieldDefUser(
            "_deepChecked",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(deepCheckedField);

        var unixProbeField = new FieldDefUser(
            "_unixProbe",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(unixProbeField);

        FieldDef? taintedField = null;
        MethodDef? onDetectedMethod = null;
        if (antiDebugStealth)
        {
            taintedField = new FieldDefUser(
                "_tainted",
                new FieldSig(module.CorLibTypes.Int32),
                FieldAttributes.Private | FieldAttributes.Static);
            typeDef.Fields.Add(taintedField);

            var stealthTicksField = new FieldDefUser(
                "_stealthTicks",
                new FieldSig(module.CorLibTypes.Int32),
                FieldAttributes.Private | FieldAttributes.Static);
            typeDef.Fields.Add(stealthTicksField);

            onDetectedMethod = CreateOnDetectedMethod(module, taintedField, stealthTicksField);
            typeDef.Methods.Add(onDetectedMethod);
        }

        var stringEmitter = new InlineStringEmitter(module, typeDef);

        MethodDef? raspInvoker = null;
        if (raspCallback is not null)
        {
            raspInvoker = RaspCallbackResolver.CreateViolationInvokerMethod(
                module,
                typeDef,
                stringEmitter,
                raspCallback,
                eventCode: (int)RaspEventKind.Debug,
                reasonText: "debug",
                suppressDefaultAction: suppressDefaultAction,
                methodName: "<raspDebug>");
        }

        MethodDef? isMacOsTraced = null;
        FieldDef? nativeProbeField = null;
        MethodDef? isDebuggerPresent = null;
        MethodDef? getCurrentProcess = null;
        MethodDef? checkRemote = null;
        MethodDef? ntQueryInfo = null;
        if (emitNativeChecks)
        {
            var getPid = CreateNativePInvoke(
                module, "libc", "getpid",
                MethodSig.CreateStatic(module.CorLibTypes.Int32));
            var sysctl = CreateNativePInvoke(
                module, "libc", "sysctl",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Int32,
                    new SZArraySig(module.CorLibTypes.Int32),
                    module.CorLibTypes.UInt32,
                    new SZArraySig(module.CorLibTypes.Byte),
                    new ByRefSig(module.CorLibTypes.IntPtr),
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.IntPtr));
            typeDef.Methods.Add(getPid);
            typeDef.Methods.Add(sysctl);

            isMacOsTraced = CreateIsMacOsTracedMethod(module, unixProbeField, getPid, sysctl);
            typeDef.Methods.Add(isMacOsTraced);

            nativeProbeField = new FieldDefUser(
                "_nativeProbe",
                new FieldSig(module.CorLibTypes.Int32),
                FieldAttributes.Private | FieldAttributes.Static);
            typeDef.Fields.Add(nativeProbeField);

            isDebuggerPresent = CreateNativePInvoke(
                module, "kernel32", "IsDebuggerPresent",
                MethodSig.CreateStatic(module.CorLibTypes.Boolean),
                PInvokeAttributes.SupportsLastError);
            getCurrentProcess = CreateNativePInvoke(
                module, "kernel32", "GetCurrentProcess",
                MethodSig.CreateStatic(module.CorLibTypes.IntPtr),
                PInvokeAttributes.SupportsLastError);
            checkRemote = CreateNativePInvoke(
                module, "kernel32", "CheckRemoteDebuggerPresent",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Boolean,
                    module.CorLibTypes.IntPtr,
                    new ByRefSig(module.CorLibTypes.Boolean)),
                PInvokeAttributes.SupportsLastError);
            ntQueryInfo = CreateNativePInvoke(
                module, "ntdll", "NtQueryInformationProcess",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.Int32,
                    new ByRefSig(module.CorLibTypes.IntPtr),
                    module.CorLibTypes.Int32,
                    new ByRefSig(module.CorLibTypes.Int32)));

            typeDef.Methods.Add(isDebuggerPresent);
            typeDef.Methods.Add(getCurrentProcess);
            typeDef.Methods.Add(checkRemote);
            typeDef.Methods.Add(ntQueryInfo);
        }

        var isUnixTraced = CreateIsUnixTracedMethod(module, unixProbeField, stringEmitter, isMacOsTraced);
        typeDef.Methods.Add(isUnixTraced);

        MethodDef? isMobileCompromised = null;
        if (enableMobileRasp)
        {
            isMobileCompromised = CreateIsMobileCompromisedMethod(module, stringEmitter);
            typeDef.Methods.Add(isMobileCompromised);
        }

        var checkMethod = CreateCheckDebuggerMethod(
            module,
            lastDeepCheckField,
            deepCheckedField,
            taintedField,
            onDetectedMethod,
            raspInvoker,
            isUnixTraced,
            isMobileCompromised,
            nativeProbeField,
            isDebuggerPresent,
            getCurrentProcess,
            checkRemote,
            ntQueryInfo,
            stringEmitter);
        typeDef.Methods.Add(checkMethod);

        module.Types.Add(typeDef);

        return typeDef;
    }

    private static MethodDef CreateOnDetectedMethod(
        ModuleDef module,
        FieldDef taintedField,
        FieldDef stealthTicksField)
    {
        var method = new MethodDefUser(
            "OnDetected",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var invalidOpExType = FrameworkReferences.Type(module, "System", "InvalidOperationException");
        var invalidOpExCtor = new MemberRefUser(
            module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            invalidOpExType);

        var retLabel = Instruction.Create(OpCodes.Ret);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, taintedField));

        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, stealthTicksField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Dup));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, stealthTicksField));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, invalidOpExCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));
        body.Instructions.Add(retLabel);

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateIsMacOsTracedMethod(
        ModuleDef module,
        FieldDef unixProbeField,
        MethodDef getPid,
        MethodDef sysctl)
    {
        var method = new MethodDefUser(
            "IsMacOsTraced",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var mibLocal = new Local(new SZArraySig(module.CorLibTypes.Int32));
        var bufLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var lenLocal = new Local(module.CorLibTypes.IntPtr);
        var tracedLocal = new Local(module.CorLibTypes.Boolean);
        body.Variables.Add(mibLocal);
        body.Variables.Add(bufLocal);
        body.Variables.Add(lenLocal);
        body.Variables.Add(tracedLocal);

        var int32Type = FrameworkReferences.Type(module, "System", "Int32");
        var byteType = FrameworkReferences.Type(module, "System", "Byte");
        var intPtrType = FrameworkReferences.Type(module, "System", "IntPtr");
        var intPtrSize = new MemberRefUser(
            module, "get_Size",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            intPtrType);
        var bitConverterType = FrameworkReferences.Type(module, "System", "BitConverter");
        var toInt32 = new MemberRefUser(
            module, "ToInt32",
            MethodSig.CreateStatic(
                module.CorLibTypes.Int32,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32),
            bitConverterType);
        var dllNotFound = FrameworkReferences.Type(module, "System", "DllNotFoundException");
        var entryNotFound = FrameworkReferences.Type(module, "System", "EntryPointNotFoundException");

        var retFalse = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, intPtrSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, retFalse));

        // mib = new int[4] { 1 /* CTL_KERN */, 14 /* KERN_PROC */, 1 /* KERN_PROC_PID */, 0 };
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, int32Type));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, mibLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, mibLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, mibLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        InlineStringEmitter.EmitSplitInt32(body, 14);
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, mibLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        // 648-byte kinfo_proc buffer on 64-bit macOS (x64 & arm64); kp_proc.p_flag is at offset 32, P_TRACED = 0x800.
        InlineStringEmitter.EmitSplitInt32(body, 648);
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, byteType));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, bufLocal));

        InlineStringEmitter.EmitSplitInt32(body, 648);
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, lenLocal));

        var tryStart = Instruction.Create(OpCodes.Ldloc, mibLocal);
        var markUnsupported = Instruction.Create(OpCodes.Ldc_I4_M1);
        var checkFlag = Instruction.Create(OpCodes.Ldloc, bufLocal);
        var leaveRet = Instruction.Create(OpCodes.Nop);
        var catchDll = Instruction.Create(OpCodes.Pop);
        var catchEntry = Instruction.Create(OpCodes.Pop);
        var retResult = Instruction.Create(OpCodes.Ldloc, tracedLocal);

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getPid));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, mibLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, bufLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, lenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, sysctl));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, markUnsupported));

        // Require exact 648-byte kinfo_proc size so FreeBSD (1088 bytes) and other non-Darwin BSDs never false-positive.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
        InlineStringEmitter.EmitSplitInt32(body, 648);
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, checkFlag));

        body.Instructions.Add(markUnsupported);
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, unixProbeField));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, leaveRet));

        body.Instructions.Add(checkFlag);
        InlineStringEmitter.EmitSplitInt32(body, 32);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, toInt32));
        InlineStringEmitter.EmitSplitInt32(body, 0x800);
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, leaveRet));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tracedLocal));

        body.Instructions.Add(leaveRet);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));

        body.Instructions.Add(catchDll);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, unixProbeField));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));

        body.Instructions.Add(catchEntry);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, unixProbeField));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));

        body.Instructions.Add(retResult);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(retFalse);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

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
            HandlerEnd = retResult,
            CatchType = entryNotFound
        });

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateNativePInvoke(
        ModuleDef module,
        string dllName,
        string name,
        MethodSig sig,
        PInvokeAttributes extraAttributes = 0)
    {
        return new MethodDefUser(
            name,
            sig,
            MethodImplAttributes.PreserveSig,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PinvokeImpl)
        {
            ImplMap = new ImplMapUser(
                new ModuleRefUser(module, dllName),
                name,
                PInvokeAttributes.CallConvWinapi | PInvokeAttributes.NoMangle | extraAttributes)
        };
    }

    private static MethodDef CreateIsUnixTracedMethod(
        ModuleDef module,
        FieldDef unixProbeField,
        InlineStringEmitter stringEmitter,
        MethodDef? isMacOsTraced)
    {
        var method = new MethodDefUser(
            "IsUnixTraced",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var textLocal = new Local(module.CorLibTypes.String);
        var idxLocal = new Local(module.CorLibTypes.Int32);
        var posLocal = new Local(module.CorLibTypes.Int32);
        var lenLocal = new Local(module.CorLibTypes.Int32);
        var chLocal = new Local(module.CorLibTypes.Int32);
        var tracedLocal = new Local(module.CorLibTypes.Boolean);
        body.Variables.Add(textLocal);
        body.Variables.Add(idxLocal);
        body.Variables.Add(posLocal);
        body.Variables.Add(lenLocal);
        body.Variables.Add(chLocal);
        body.Variables.Add(tracedLocal);

        var fileType = FrameworkReferences.Type(module, "System.IO", "File");
        var stringType = FrameworkReferences.Type(module, "System", "String");
        var stringComparisonType = FrameworkReferences.Type(module, "System", "StringComparison");

        var fileExists = new MemberRefUser(
            module, "Exists", MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String), fileType);
        var readAllText = new MemberRefUser(
            module, "ReadAllText", MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.String), fileType);
        var indexOf = new MemberRefUser(
            module, "IndexOf",
            MethodSig.CreateInstance(
                module.CorLibTypes.Int32,
                module.CorLibTypes.String,
                new ValueTypeSig(stringComparisonType)),
            stringType);
        var getLength = new MemberRefUser(
            module, "get_Length", MethodSig.CreateInstance(module.CorLibTypes.Int32), stringType);
        var getChars = new MemberRefUser(
            module, "get_Chars", MethodSig.CreateInstance(module.CorLibTypes.Char, module.CorLibTypes.Int32), stringType);

        var decodeProcStatus = stringEmitter.Emit("/proc/self/status");
        var decodeTracerPid = stringEmitter.Emit("TracerPid:");
        var retFalseDirect = Instruction.Create(OpCodes.Ldc_I4_0);
        var tryStart = Instruction.Create(OpCodes.Call, decodeProcStatus);
        var readFile = Instruction.Create(OpCodes.Call, decodeProcStatus);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, posLocal);
        var loopBody = Instruction.Create(OpCodes.Ldloc, textLocal);
        var advance = Instruction.Create(OpCodes.Ldloc, posLocal);
        var leaveDone = Instruction.Create(OpCodes.Nop);
        var catchStart = Instruction.Create(OpCodes.Pop);
        var retResult = Instruction.Create(OpCodes.Ldloc, tracedLocal);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, unixProbeField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, retFalseDirect));

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, fileExists));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, readFile));
        if (isMacOsTraced != null)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Call, isMacOsTraced));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tracedLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));
        }
        else
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
            body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, unixProbeField));
            body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));
        }

        body.Instructions.Add(readFile);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readAllText));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, textLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, textLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, decodeTracerPid));
        body.Instructions.Add(Instruction.CreateLdcI4((int)StringComparison.Ordinal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, indexOf));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, idxLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, idxLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, leaveDone));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, idxLocal));
        body.Instructions.Add(Instruction.CreateLdcI4("TracerPid:".Length));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, posLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, textLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, lenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, posLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getChars));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, chLocal));

        // Skip whitespace (' ' and '\t') after "TracerPid:"
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, chLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(' '));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, advance));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, chLocal));
        body.Instructions.Add(Instruction.CreateLdcI4('\t'));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, advance));

        // Stop on non-digit; fail if any digit != '0'
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, chLocal));
        body.Instructions.Add(Instruction.CreateLdcI4('0'));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, leaveDone));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, chLocal));
        body.Instructions.Add(Instruction.CreateLdcI4('9'));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, leaveDone));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, chLocal));
        body.Instructions.Add(Instruction.CreateLdcI4('0'));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, advance));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tracedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));

        body.Instructions.Add(advance);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, posLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, lenLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        body.Instructions.Add(leaveDone);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));

        body.Instructions.Add(catchStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, unixProbeField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tracedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, retResult));

        body.Instructions.Add(retResult);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(retFalseDirect);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchStart,
            HandlerStart = catchStart,
            HandlerEnd = retResult,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });

        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    /// <summary>
    /// Emits managed Android/iOS Mobile RASP checks (<c>IsMobileCompromised()</c>) probing
    /// well-known root/jailbreak filesystem paths and <c>/proc/self/maps</c> for Frida, Magisk,
    /// Xposed, and Substrate instrumentation libraries. Uses zero P/Invoke so it runs cleanly on
    /// .NET MAUI Android/iOS, Unity IL2CPP, and NativeAOT.
    /// </summary>
    private static MethodDef CreateIsMobileCompromisedMethod(
        ModuleDef module,
        InlineStringEmitter stringEmitter)
    {
        var method = new MethodDefUser(
            "IsMobileCompromised",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var mapsLocal = new Local(module.CorLibTypes.String);
        body.Variables.Add(mapsLocal);

        var fileType = FrameworkReferences.Type(module, "System.IO", "File");
        var fileExists = new MemberRefUser(
            module, "Exists",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String),
            fileType);
        var fileReadAllText = new MemberRefUser(
            module, "ReadAllText",
            MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.String),
            fileType);
        var stringType = FrameworkReferences.Type(module, "System", "String");
        var stringComparisonType = FrameworkReferences.Type(module, "System", "StringComparison");
        var indexOf = new MemberRefUser(
            module, "IndexOf",
            MethodSig.CreateInstance(
                module.CorLibTypes.Int32,
                module.CorLibTypes.String,
                new ValueTypeSig(stringComparisonType)),
            stringType);
        var exType = FrameworkReferences.Type(module, "System", "Exception");

        var returnFalse = Instruction.Create(OpCodes.Ldc_I4_0);
        var returnTrue = Instruction.Create(OpCodes.Ldc_I4_1);

        var indicatorPaths = new[]
        {
            // Android-specific root & Magisk indicators (never present on standard desktop Linux)
            "/system/app/Superuser.apk",
            "/system/bin/su",
            "/system/xbin/su",
            "/data/local/xbin/su",
            "/sbin/.magisk",
            "/data/adb/magisk",
            // iOS-specific jailbreak & hooking indicators (never present on desktop macOS/Linux)
            "/Applications/Cydia.app",
            "/Library/MobileSubstrate/MobileSubstrate.dylib",
            "/private/var/lib/apt",
            "/usr/lib/libfrida-gadget.dylib"
        };

        var tryStart = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(tryStart);

        foreach (var path in indicatorPaths)
        {
            var nextPath = Instruction.Create(OpCodes.Nop);
            body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit(path)));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, fileExists));
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, nextPath));
            body.Instructions.Add(Instruction.Create(OpCodes.Leave, returnTrue));
            body.Instructions.Add(nextPath);
        }

        // Scan /proc/self/maps for Frida, Magisk, Xposed, or Substrate runtime injection.
        var afterMaps = Instruction.Create(OpCodes.Leave, returnFalse);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("/proc/self/maps")));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, fileExists));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterMaps));

        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("/proc/self/maps")));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, fileReadAllText));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, mapsLocal));

        var hookMarkers = new[] { "frida", "gum-js-loop", "xposed", "libsubstrate" };
        foreach (var marker in hookMarkers)
        {
            var nextMarker = Instruction.Create(OpCodes.Nop);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, mapsLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit(marker)));
            body.Instructions.Add(Instruction.CreateLdcI4((int)StringComparison.OrdinalIgnoreCase));
            body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, indexOf));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Blt, nextMarker));
            body.Instructions.Add(Instruction.Create(OpCodes.Leave, returnTrue));
            body.Instructions.Add(nextMarker);
        }

        body.Instructions.Add(afterMaps);

        var catchStart = Instruction.Create(OpCodes.Pop);
        body.Instructions.Add(catchStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, returnFalse));

        body.Instructions.Add(returnFalse);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(returnTrue);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchStart,
            HandlerStart = catchStart,
            HandlerEnd = returnFalse,
            CatchType = exType
        });

        body.KeepOldMaxStack = true;
        body.MaxStack = 6;
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
        return method;
    }

    private MethodDef CreateCheckDebuggerMethod(
        ModuleDef module,
        FieldDef lastDeepCheckField,
        FieldDef deepCheckedField,
        FieldDef? taintedField,
        MethodDef? onDetectedMethod,
        MethodDef? raspInvoker,
        MethodDef isUnixTraced,
        MethodDef? isMobileCompromised,
        FieldDef? nativeProbeField,
        MethodDef? isDebuggerPresent,
        MethodDef? getCurrentProcess,
        MethodDef? checkRemote,
        MethodDef? ntQueryInfo,
        InlineStringEmitter stringEmitter)
    {
        var method = new MethodDefUser(
            "Check",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var remoteLocal = new Local(module.CorLibTypes.Boolean);
        var tickLocal = new Local(module.CorLibTypes.Int32);
        var platformLocal = new Local(module.CorLibTypes.Int32);
        var envValLocal = new Local(module.CorLibTypes.String);
        body.Variables.Add(remoteLocal);
        body.Variables.Add(tickLocal);
        body.Variables.Add(platformLocal);
        body.Variables.Add(envValLocal);

        Local? debugPortLocal = null;
        Local? retLenLocal = null;
        if (nativeProbeField != null)
        {
            debugPortLocal = new Local(module.CorLibTypes.IntPtr);
            retLenLocal = new Local(module.CorLibTypes.Int32);
            body.Variables.Add(debugPortLocal);
            body.Variables.Add(retLenLocal);
        }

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
        var getEnvVar = new MemberRefUser(
            module, "GetEnvironmentVariable",
            MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.String), env);
        var operatingSystemType = FrameworkReferences.Type(module, "System", "OperatingSystem");
        var platformIdType = FrameworkReferences.Type(module, "System", "PlatformID");
        var getOsVersion = new MemberRefUser(
            module, "get_OSVersion",
            MethodSig.CreateStatic(new ClassSig(operatingSystemType)), env);
        var getPlatform = new MemberRefUser(
            module, "get_Platform",
            MethodSig.CreateInstance(new ValueTypeSig(platformIdType)), operatingSystemType);
        var stringType = FrameworkReferences.Type(module, "System", "String");
        var stringComparisonType = FrameworkReferences.Type(module, "System", "StringComparison");
        var stringEquals = new MemberRefUser(
            module, "Equals",
            MethodSig.CreateStatic(
                module.CorLibTypes.Boolean,
                module.CorLibTypes.String,
                module.CorLibTypes.String,
                new ValueTypeSig(stringComparisonType)),
            stringType);
        var isNullOrEmpty = new MemberRefUser(
            module, "IsNullOrEmpty",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String),
            stringType);
        var dllNotFound = FrameworkReferences.Type(module, "System", "DllNotFoundException");
        var entryNotFound = FrameworkReferences.Type(module, "System", "EntryPointNotFoundException");

        var afterTry = Instruction.Create(OpCodes.Call, getTickCount);
        var afterAttached = Instruction.Create(OpCodes.Nop);
        var nextFail = FailKind.Exit;
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isAttachedGetter));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterAttached));
        EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: false);
        body.Instructions.Add(afterAttached);

        // Run deep managed/env/OS probes on first call and then at most once every 500ms.
        var runDeepCheck = Instruction.Create(OpCodes.Call, getTickCount);
        if (taintedField != null && onDetectedMethod != null)
        {
            var notTainted = Instruction.Create(OpCodes.Ldsfld, deepCheckedField);
            body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, taintedField));
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, notTainted));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, onDetectedMethod));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            body.Instructions.Add(notTainted);
        }
        else
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, deepCheckedField));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, runDeepCheck));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getTickCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, lastDeepCheckField));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.CreateLdcI4(500));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, runDeepCheck));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.Instructions.Add(runDeepCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, lastDeepCheckField));
        body.Instructions.Add(Instruction.CreateLdcI4(1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, deepCheckedField));

        var afterLogging = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isLogging));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterLogging));
        EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: false);
        body.Instructions.Add(afterLogging);

        // Active CLR profiler and startup-hook environment checks (all profiles)
        EmitProfilerEnvCheck(body, module, envValLocal, getEnvVar, stringEquals, stringEmitter, "CORECLR_ENABLE_PROFILING", ref nextFail, onDetectedMethod, raspInvoker, afterTry);
        EmitProfilerEnvCheck(body, module, envValLocal, getEnvVar, stringEquals, stringEmitter, "COR_ENABLE_PROFILING", ref nextFail, onDetectedMethod, raspInvoker, afterTry);

        var afterStartupHooks = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("DOTNET_STARTUP_HOOKS")));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getEnvVar));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, isNullOrEmpty));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, afterStartupHooks));
        EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: false);
        body.Instructions.Add(afterStartupHooks);

        // Platform gate: Unix (/proc/self/status TracerPid or macOS sysctl P_TRACED) and Win32NT (kernel32 + ntdll)
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getOsVersion));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getPlatform));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, platformLocal));

        var checkUnix = Instruction.Create(OpCodes.Call, isUnixTraced);
        var afterUnix = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, platformLocal));
        body.Instructions.Add(Instruction.CreateLdcI4((int)PlatformID.Unix));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, checkUnix));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, platformLocal));
        body.Instructions.Add(Instruction.CreateLdcI4((int)PlatformID.MacOSX));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, afterUnix));
        body.Instructions.Add(checkUnix);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterUnix));
        EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: false);
        body.Instructions.Add(afterUnix);

        if (isMobileCompromised != null)
        {
            var checkMobile = Instruction.Create(OpCodes.Call, isMobileCompromised);
            var afterMobile = Instruction.Create(OpCodes.Nop);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, platformLocal));
            body.Instructions.Add(Instruction.CreateLdcI4((int)PlatformID.Unix));
            body.Instructions.Add(Instruction.Create(OpCodes.Beq, checkMobile));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, platformLocal));
            body.Instructions.Add(Instruction.CreateLdcI4((int)PlatformID.MacOSX));
            body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, afterMobile));
            body.Instructions.Add(checkMobile);
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterMobile));
            EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: false);
            body.Instructions.Add(afterMobile);
        }

        if (nativeProbeField != null && isDebuggerPresent != null && getCurrentProcess != null &&
            checkRemote != null && ntQueryInfo != null && debugPortLocal != null && retLenLocal != null)
        {
            var intPtrSize = new MemberRefUser(
                module, "get_Size",
                MethodSig.CreateStatic(module.CorLibTypes.Int32),
                FrameworkReferences.Type(module, "System", "IntPtr"));

            var tryStart = Instruction.Create(OpCodes.Call, isDebuggerPresent);
            var afterPresent = Instruction.Create(OpCodes.Call, getCurrentProcess);
            var afterRemote = Instruction.Create(OpCodes.Ldc_I4_0);
            var afterDebugPort = Instruction.Create(OpCodes.Ldc_I4_0);
            var afterDebugObj = Instruction.Create(OpCodes.Ldc_I4_1);
            var afterNtQuery = Instruction.Create(OpCodes.Ldc_I4_1);
            var catchDll = Instruction.Create(OpCodes.Pop);
            var catchEntry = Instruction.Create(OpCodes.Pop);

            // Gate Windows native P/Invokes behind PlatformID.Win32NT so Linux/macOS emit 0 exceptions.
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, platformLocal));
            body.Instructions.Add(Instruction.CreateLdcI4((int)PlatformID.Win32NT));
            body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, afterTry));

            // Avoid per-call DllNotFoundException storms once native P/Invoke fails.
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, nativeProbeField));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Blt, afterTry));

            body.Instructions.Add(tryStart);
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterPresent));
            EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: true);

            body.Instructions.Add(afterPresent);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, remoteLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, remoteLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, checkRemote));
            var afterProtectOk = Instruction.Create(OpCodes.Ldloc, remoteLocal);
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterRemote));
            body.Instructions.Add(afterProtectOk);
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterRemote));
            EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: true);

            // ntdll!NtQueryInformationProcess(GetCurrentProcess(), ProcessDebugPort=7, ref debugPort, IntPtr.Size, out retLen)
            body.Instructions.Add(afterRemote);
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLenLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getCurrentProcess));
            body.Instructions.Add(Instruction.CreateLdcI4(7)); // ProcessDebugPort
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, intPtrSize));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, retLenLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, ntQueryInfo));
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, afterDebugPort));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
            body.Instructions.Add(Instruction.Create(OpCodes.Beq, afterDebugPort));
            EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: true);

            // ntdll!NtQueryInformationProcess(GetCurrentProcess(), ProcessDebugObjectHandle=30, ref debugPort, IntPtr.Size, out retLen)
            body.Instructions.Add(afterDebugPort);
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLenLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getCurrentProcess));
            body.Instructions.Add(Instruction.CreateLdcI4(30)); // ProcessDebugObjectHandle
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, intPtrSize));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, retLenLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, ntQueryInfo));
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, afterDebugObj));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
            body.Instructions.Add(Instruction.Create(OpCodes.Beq, afterDebugObj));
            EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: true);

            // ntdll!NtQueryInformationProcess(GetCurrentProcess(), ProcessDebugFlags=31, ref debugFlags, 4, out retLen)
            // Returns 0 (STATUS_SUCCESS) with debugFlags == 0 when a debugger is attached (NoDebugInherit == 0).
            body.Instructions.Add(afterDebugObj);
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, retLenLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getCurrentProcess));
            body.Instructions.Add(Instruction.CreateLdcI4(31)); // ProcessDebugFlags
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, debugPortLocal));
            body.Instructions.Add(Instruction.CreateLdcI4(4));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, retLenLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, ntQueryInfo));
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, afterNtQuery));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, debugPortLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, afterNtQuery));
            EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, afterTry, useLeaveForStealthExit: true);

            body.Instructions.Add(afterNtQuery);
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
        InlineStringEmitter.EmitSplitInt32(body, 0x5A5A);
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

    private static void EmitProfilerEnvCheck(
        CilBody body,
        ModuleDef module,
        Local envValLocal,
        MemberRef getEnvVar,
        MemberRef stringEquals,
        InlineStringEmitter stringEmitter,
        string varName,
        ref FailKind nextFail,
        MethodDef? onDetectedMethod,
        MethodDef? raspInvoker,
        Instruction stealthExitTarget)
    {
        var afterCheck = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit(varName)));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getEnvVar));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, envValLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, envValLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("1")));
        body.Instructions.Add(Instruction.CreateLdcI4((int)StringComparison.Ordinal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEquals));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, afterCheck));
        EmitFail(body, module, stringEmitter, ref nextFail, onDetectedMethod, raspInvoker, stealthExitTarget, useLeaveForStealthExit: false);
        body.Instructions.Add(afterCheck);
    }

    private static void EmitFail(
        CilBody body,
        ModuleDef module,
        InlineStringEmitter stringEmitter,
        ref FailKind nextFail,
        MethodDef? onDetectedMethod,
        MethodDef? raspInvoker,
        Instruction stealthExitTarget,
        bool useLeaveForStealthExit)
    {
        if (raspInvoker != null)
        {
            var runDefaultFail = Instruction.Create(OpCodes.Nop);
            body.Instructions.Add(Instruction.Create(OpCodes.Call, raspInvoker));
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, runDefaultFail));
            body.Instructions.Add(Instruction.Create(useLeaveForStealthExit ? OpCodes.Leave : OpCodes.Br, stealthExitTarget));
            body.Instructions.Add(runDefaultFail);
        }

        if (onDetectedMethod != null)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Call, onDetectedMethod));
            body.Instructions.Add(Instruction.Create(useLeaveForStealthExit ? OpCodes.Leave : OpCodes.Br, stealthExitTarget));
            return;
        }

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
                body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit(string.Empty)));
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

    private static bool IsEligibleMethodBody(MethodDef method) =>
        method.HasBody &&
        !method.IsPinvokeImpl &&
        !method.IsAbstract &&
        method.Body.Instructions.Count > 0;

    /// <summary>
    /// Selects non-trivial methods for targeted <c>Check()</c> injection so tiny property
    /// accessors and trivial leaf helpers are spared unless minimum-coverage fallback needs them.
    /// </summary>
    internal static bool QualifiesForDebuggerCheck(MethodDef method)
    {
        if (!IsEligibleMethodBody(method))
            return false;

        if (method.IsGetter || method.IsSetter || method.IsAddOn || method.IsRemoveOn || method.IsFire)
            return false;

        var instructions = method.Body.Instructions;
        if (method.IsStaticConstructor)
            return method.DeclaringType?.IsGlobalModuleType != true && instructions.Count >= 4;

        if (instructions.Count >= 8)
            return true;

        var callCount = 0;
        foreach (var instr in instructions)
        {
            var flow = instr.OpCode.FlowControl;
            if (instr.OpCode == OpCodes.Switch || flow is FlowControl.Branch or FlowControl.Cond_Branch)
                return true;

            if (flow == FlowControl.Call)
            {
                callCount++;
                if (callCount >= 2)
                    return true;
            }
        }

        return false;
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
