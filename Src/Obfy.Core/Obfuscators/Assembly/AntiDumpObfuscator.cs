using System.Runtime.InteropServices;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Injects an in-memory PE-header wipe at module load and, on Windows X86/X64/ARM64, overwrites
/// the start of <c>dbghelp!MiniDumpWriteDump</c> (<c>GetModuleHandleW</c> with a
/// <c>LoadLibraryExW(..., LOAD_LIBRARY_SEARCH_SYSTEM32)</c> fallback so lazy in-process loads are caught)
/// and already-loaded <c>dbgcore!MiniDumpWriteDump</c> (<c>GetModuleHandleW</c>-only) atomically with a
/// return-0 stub (<c>31 C0 C3</c> on x64 via <c>WriteInt32</c>, <c>31 C0 C2 1C 00</c> on x86 via
/// <c>WriteInt64</c>, or <c>mov w0,#0; ret</c> on ARM64 via <c>WriteInt64</c>), flushes the instruction
/// cache, and restores page protection.
/// Missing modules and non-Windows throws are caught in <c>Wipe</c> so the app still starts.
/// </summary>
public class AntiDumpObfuscator : IObfuscator
{
    private readonly ILogger<AntiDumpObfuscator> _logger;

    public AntiDumpObfuscator(ILogger<AntiDumpObfuscator> logger)
    {
        _logger = logger;
    }

    public string Name => "AntiDump";

    public int Priority => (int)ObfuscationPhase.AntiDump;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) =>
        settings.Protection.AntiDump && RuntimeProfileGating.AllowsPeMutation(settings.RuntimeProfile);

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var module = context.RequireModule();
        var stats = new ObfuscationStatistics();

        try
        {
            var antiDumpType = InjectAntiDumpType(module);
            RuntimeInjection.Register(context, antiDumpType);
            var wipe = antiDumpType.FindMethod("Wipe")
                ?? throw new InvalidOperationException("Anti-dump wipe method was not injected.");

            RuntimeInjection.AppendHelperModuleInitializerCall(context, module, wipe);
            stats.ProtectionsApplied++;

            const string windowsWarning =
                "Anti-dump is Windows-only (kernel32 VirtualProtect / dbghelp.dll and dbgcore.dll via GetModuleHandleW + LoadLibraryExW, plus advapi32 SetSecurityInfo process DACL hardening and SetErrorMode). " +
                "MiniDumpWriteDump is atomically patched for X86/X64/ARM64 (WriteInt32/WriteInt64 + FlushInstructionCache), and the process DACL blocks non-elevated external OpenProcess(PROCESS_VM_READ) dumpers. " +
                "Elevated processes with SeDebugPrivilege or kernel dumpers can still bypass user-mode protections. " +
                "PE-wipe and DACL failures are swallowed at runtime.";
            context.Warnings.Add(windowsWarning);
            _logger.LogWarning("{Warning}", windowsWarning);

            _logger.LogInformation("Injected anti-dump protection");
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Anti-dump injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Anti-dump injection failed: {ex.Message}", ex));
        }
    }

    private static TypeDef InjectAntiDumpType(ModuleDef module)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<AntiDump>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        var virtualProtect = CreateVirtualProtect(module);
        typeDef.Methods.Add(virtualProtect);
        var getModuleHandle = CreateKernel32PInvoke(module, "GetModuleHandleW",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr, module.CorLibTypes.String),
            PInvokeAttributes.CharSetUnicode);
        var loadLibraryEx = CreateKernel32PInvoke(module, "LoadLibraryExW",
            MethodSig.CreateStatic(
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.String,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.UInt32),
            PInvokeAttributes.CharSetUnicode);
        var getProc = CreateKernel32PInvoke(module, "GetProcAddress",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr, module.CorLibTypes.IntPtr, module.CorLibTypes.String),
            PInvokeAttributes.CharSetAnsi);
        var getCurrentProcess = CreateKernel32PInvoke(module, "GetCurrentProcess",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr));
        var flushInstructionCache = CreateKernel32PInvoke(module, "FlushInstructionCache",
            MethodSig.CreateStatic(
                module.CorLibTypes.Boolean,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.UIntPtr));
        var setErrorMode = CreateKernel32PInvoke(module, "SetErrorMode",
            MethodSig.CreateStatic(module.CorLibTypes.UInt32, module.CorLibTypes.UInt32));
        var localFree = CreateKernel32PInvoke(module, "LocalFree",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr, module.CorLibTypes.IntPtr));
        var convertSddl = CreateAdvapi32PInvoke(module, "ConvertStringSecurityDescriptorToSecurityDescriptorW",
            MethodSig.CreateStatic(
                module.CorLibTypes.Boolean,
                module.CorLibTypes.String,
                module.CorLibTypes.UInt32,
                new ByRefSig(module.CorLibTypes.IntPtr),
                module.CorLibTypes.IntPtr),
            PInvokeAttributes.CharSetUnicode);
        var getSdDacl = CreateAdvapi32PInvoke(module, "GetSecurityDescriptorDacl",
            MethodSig.CreateStatic(
                module.CorLibTypes.Boolean,
                module.CorLibTypes.IntPtr,
                new ByRefSig(module.CorLibTypes.Boolean),
                new ByRefSig(module.CorLibTypes.IntPtr),
                new ByRefSig(module.CorLibTypes.Boolean)));
        var setSecurityInfo = CreateAdvapi32PInvoke(module, "SetSecurityInfo",
            MethodSig.CreateStatic(
                module.CorLibTypes.UInt32,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.Int32,
                module.CorLibTypes.UInt32,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.IntPtr));
        typeDef.Methods.Add(getModuleHandle);
        typeDef.Methods.Add(loadLibraryEx);
        typeDef.Methods.Add(getProc);
        typeDef.Methods.Add(getCurrentProcess);
        typeDef.Methods.Add(flushInstructionCache);
        typeDef.Methods.Add(setErrorMode);
        typeDef.Methods.Add(localFree);
        typeDef.Methods.Add(convertSddl);
        typeDef.Methods.Add(getSdDacl);
        typeDef.Methods.Add(setSecurityInfo);
        var stringEmitter = new InlineStringEmitter(module, typeDef);
        var neutralize = CreateNeutralizeDumpers(
            module, virtualProtect, getModuleHandle, loadLibraryEx, getProc, getCurrentProcess, flushInstructionCache, stringEmitter);
        var hardenExternal = CreateHardenExternalAccess(
            module, getCurrentProcess, setErrorMode, localFree, convertSddl, getSdDacl, setSecurityInfo, stringEmitter);
        typeDef.Methods.Add(neutralize);
        typeDef.Methods.Add(hardenExternal);
        typeDef.Methods.Add(CreateWipeMethod(module, typeDef, virtualProtect, neutralize, hardenExternal));
        module.Types.Add(typeDef);
        return typeDef;
    }

    private static MethodDef CreateVirtualProtect(ModuleDef module)
    {
        var uint32 = module.CorLibTypes.UInt32;
        var method = new MethodDefUser(
            "VirtualProtect",
            MethodSig.CreateStatic(
                module.CorLibTypes.Boolean,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.UIntPtr,
                uint32,
                new ByRefSig(uint32)),
            MethodImplAttributes.PreserveSig,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PinvokeImpl)
        {
            ImplMap = new ImplMapUser(
                new ModuleRefUser(module, "kernel32"),
                "VirtualProtect",
                PInvokeAttributes.SupportsLastError | PInvokeAttributes.CallConvWinapi | PInvokeAttributes.NoMangle)
        };
        return method;
    }

    private static MethodDef CreateKernel32PInvoke(
        ModuleDef module, string name, MethodSig sig, PInvokeAttributes charSet = 0)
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
                PInvokeAttributes.SupportsLastError | PInvokeAttributes.CallConvWinapi | PInvokeAttributes.NoMangle | charSet)
        };
    }

    private static MethodDef CreateAdvapi32PInvoke(
        ModuleDef module, string name, MethodSig sig, PInvokeAttributes charSet = 0)
    {
        return new MethodDefUser(
            name,
            sig,
            MethodImplAttributes.PreserveSig,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PinvokeImpl)
        {
            ImplMap = new ImplMapUser(
                new ModuleRefUser(module, "advapi32"),
                name,
                PInvokeAttributes.SupportsLastError | PInvokeAttributes.CallConvWinapi | PInvokeAttributes.NoMangle | charSet)
        };
    }

    /// <summary>
    /// Hardens the current Windows process kernel object DACL via <c>advapi32!SetSecurityInfo</c> so
    /// non-elevated external processes cannot open a handle with <c>PROCESS_VM_READ</c>,
    /// <c>PROCESS_VM_WRITE</c>, <c>PROCESS_VM_OPERATION</c>, <c>PROCESS_DUP_HANDLE</c>, or
    /// <c>PROCESS_CREATE_THREAD</c> (retaining <c>SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION</c>
    /// so parent wait/exit-code checks continue working), and suppresses Windows crash-dump UI via
    /// <c>SetErrorMode</c>.
    /// </summary>
    private static MethodDef CreateHardenExternalAccess(
        ModuleDef module,
        MethodDef getCurrentProcess,
        MethodDef setErrorMode,
        MethodDef localFree,
        MethodDef convertSddl,
        MethodDef getSdDacl,
        MethodDef setSecurityInfo,
        InlineStringEmitter stringEmitter)
    {
        // D:P = protected DACL (blocks inherited ACEs).
        // (A;;0x00101000;;;WD) = Allow SYNCHRONIZE (0x00100000) | PROCESS_QUERY_LIMITED_INFORMATION (0x00001000) to Everyone.
        const string restrictiveSddl = "D:P(A;;0x00101000;;;WD)";
        const int seKernelObject = 6;
        // DACL_SECURITY_INFORMATION (0x00000004) | PROTECTED_DACL_SECURITY_INFORMATION (0x80000000)
        const int daclProtectedInfo = unchecked((int)0x80000004u);
        // SEM_FAILCRITICALERRORS (0x0001) | SEM_NOGPFAULTERRORBOX (0x0002)
        const int errorModeFlags = 0x0003;

        var method = new MethodDefUser(
            "HardenExternalAccess",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var sdLocal = new Local(module.CorLibTypes.IntPtr);
        var daclPresentLocal = new Local(module.CorLibTypes.Boolean);
        var daclLocal = new Local(module.CorLibTypes.IntPtr);
        var daclDefaultedLocal = new Local(module.CorLibTypes.Boolean);
        body.Variables.Add(sdLocal);
        body.Variables.Add(daclPresentLocal);
        body.Variables.Add(daclLocal);
        body.Variables.Add(daclDefaultedLocal);

        var ret = Instruction.Create(OpCodes.Ret);
        var leaveEnd = Instruction.Create(OpCodes.Leave, ret);
        var finallyStart = Instruction.Create(OpCodes.Ldloc, sdLocal);
        var finallyEnd = Instruction.Create(OpCodes.Endfinally);

        // Suppress WER crash-dump dialogs on unhandled faults.
        InlineStringEmitter.EmitSplitInt32(body, errorModeFlags);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, setErrorMode));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        // Convert SDDL -> SECURITY_DESCRIPTOR (encoded via InlineStringEmitter; zero ldstr).
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit(restrictiveSddl)));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1)); // SDDL_REVISION_1
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, sdLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, convertSddl));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, ret));

        var tryStart = Instruction.Create(OpCodes.Ldloc, sdLocal);
        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, daclPresentLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, daclLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, daclDefaultedLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getSdDacl));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, leaveEnd));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, daclPresentLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, leaveEnd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, daclLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveEnd));

        body.Instructions.Add(Instruction.Create(OpCodes.Call, getCurrentProcess));
        body.Instructions.Add(Instruction.CreateLdcI4(seKernelObject));
        InlineStringEmitter.EmitSplitInt32(body, daclProtectedInfo);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, daclLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, setSecurityInfo));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(leaveEnd);

        // finally { if (sd != IntPtr.Zero) LocalFree(sd); }
        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, finallyEnd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sdLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, localFree));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(finallyEnd);

        body.Instructions.Add(ret);

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = ret
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateNeutralizeDumpers(
        ModuleDef module,
        MethodDef virtualProtect,
        MethodDef getModuleHandle,
        MethodDef loadLibraryEx,
        MethodDef getProcAddress,
        MethodDef getCurrentProcess,
        MethodDef flushInstructionCache,
        InlineStringEmitter stringEmitter)
    {
        const int loadLibrarySearchSystem32 = 0x00000800;
        var method = new MethodDefUser(
            "NeutralizeDumpers",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;
        var supportsRuntimeInfo = FrameworkReferences.SupportsRuntimeInformation(module);
        TypeSig archSig;
        MemberRefUser getProcessArchitecture;
        int x86;
        int x64;
        int arm64;
        if (supportsRuntimeInfo)
        {
            var architectureType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "Architecture");
            var runtimeInformationType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "RuntimeInformation");
            archSig = new ValueTypeSig(architectureType);
            getProcessArchitecture = new MemberRefUser(module, "get_ProcessArchitecture",
                MethodSig.CreateStatic(archSig), runtimeInformationType);
            x86 = (int)Architecture.X86;
            x64 = (int)Architecture.X64;
            arm64 = (int)Architecture.Arm64;
        }
        else
        {
            // .NET Framework before 4.7.1 has no RuntimeInformation. Reject ARM/ARM64 hosts via
            // PROCESSOR_ARCHITECTURE, then distinguish x86 from x64 by pointer size.
            archSig = module.CorLibTypes.Int32;
            getProcessArchitecture = new MemberRefUser(module, "get_Size",
                MethodSig.CreateStatic(module.CorLibTypes.Int32), FrameworkReferences.Type(module, "System", "IntPtr"));
            x86 = 4;
            x64 = 8;
            arm64 = -1;
        }

        var archLocal = new Local(archSig);
        var patchKindLocal = new Local(module.CorLibTypes.Int32); // 0=x86, 1=x64, 2=arm64
        var sizeLocal = new Local(module.CorLibTypes.Int32);
        var modulesLocal = new Local(new SZArraySig(module.CorLibTypes.String));
        var idxLocal = new Local(module.CorLibTypes.Int32);
        var moduleLocal = new Local(module.CorLibTypes.IntPtr);
        var procLocal = new Local(module.CorLibTypes.IntPtr);
        var oldProtect = new Local(module.CorLibTypes.UInt32);
        var restoredProtect = new Local(module.CorLibTypes.UInt32);
        var val32Local = new Local(module.CorLibTypes.Int32);
        var val64Local = new Local(module.CorLibTypes.Int64);
        body.Variables.Add(archLocal);
        body.Variables.Add(patchKindLocal);
        body.Variables.Add(sizeLocal);
        body.Variables.Add(modulesLocal);
        body.Variables.Add(idxLocal);
        body.Variables.Add(moduleLocal);
        body.Variables.Add(procLocal);
        body.Variables.Add(oldProtect);
        body.Variables.Add(restoredProtect);
        body.Variables.Add(val32Local);
        body.Variables.Add(val64Local);

        var marshalType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "Marshal");
        var readByte = new MemberRefUser(module, "ReadByte",
            MethodSig.CreateStatic(
                module.CorLibTypes.Byte,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.Int32),
            marshalType);
        var writeInt32 = new MemberRefUser(module, "WriteInt32",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            marshalType);
        var writeInt64 = new MemberRefUser(module, "WriteInt64",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                module.CorLibTypes.IntPtr,
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int64),
            marshalType);

        var ret = Instruction.Create(OpCodes.Ret);
        var setX86 = Instruction.Create(OpCodes.Ldc_I4_0);
        var setX64 = Instruction.Create(OpCodes.Ldc_I4_1);
        var setArm64 = Instruction.Create(OpCodes.Ldc_I4_2);
        var initModules = Instruction.Create(OpCodes.Ldc_I4_2);
        var loopCheck = Instruction.Create(OpCodes.Ldloc, idxLocal);
        var loopBody = Instruction.Create(OpCodes.Ldloc, modulesLocal);
        var haveModule = Instruction.Create(OpCodes.Ldloc, moduleLocal);
        var nextIter = Instruction.Create(OpCodes.Ldloc, idxLocal);
        var patchX86 = Instruction.Create(OpCodes.Ldc_I8, 0x001CC2C031L);
        var patchX64 = Instruction.Create(OpCodes.Ldloc, procLocal);
        var patchArm64 = Instruction.Create(OpCodes.Ldloc, procLocal);
        var flushCache = Instruction.Create(OpCodes.Call, getCurrentProcess);

        if (!supportsRuntimeInfo)
        {
            var procArchLocal = new Local(module.CorLibTypes.String);
            body.Variables.Add(procArchLocal);
            var envType = FrameworkReferences.Type(module, "System", "Environment");
            var stringType = FrameworkReferences.Type(module, "System", "String");
            var stringComparisonType = FrameworkReferences.Type(module, "System", "StringComparison");
            var getEnvVar = new MemberRefUser(module, "GetEnvironmentVariable",
                MethodSig.CreateStatic(module.CorLibTypes.String, module.CorLibTypes.String), envType);
            var indexOf = new MemberRefUser(module, "IndexOf",
                MethodSig.CreateInstance(
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.String,
                    new ValueTypeSig(stringComparisonType)),
                stringType);

            var checkPtrSize = Instruction.Create(OpCodes.Call, getProcessArchitecture);
            body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("PROCESSOR_ARCHITECTURE")));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getEnvVar));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, procArchLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procArchLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, checkPtrSize));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procArchLocal));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("ARM")));
            body.Instructions.Add(Instruction.CreateLdcI4((int)StringComparison.OrdinalIgnoreCase));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, indexOf));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Bge, ret));
            body.Instructions.Add(checkPtrSize);
        }
        else
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Call, getProcessArchitecture));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, archLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, archLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(x86));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, setX86));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, archLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(x64));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, setX64));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, archLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(arm64));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, setArm64));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, ret));

        body.Instructions.Add(setX86);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, patchKindLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(8));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, initModules));

        body.Instructions.Add(setX64);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, patchKindLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(4));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, initModules));

        body.Instructions.Add(setArm64);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, patchKindLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(8));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sizeLocal));

        // modules = new[] { "dbghelp.dll", "dbgcore.dll" }
        body.Instructions.Add(initModules);
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.String.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Dup));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("dbghelp.dll")));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Dup));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("dbgcore.dll")));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, modulesLocal));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, idxLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        // For both dbghelp.dll and dbgcore.dll, check GetModuleHandleW and fall back to
        // LoadLibraryExW(..., LOAD_LIBRARY_SEARCH_SYSTEM32) so lazy in-process loads are caught.
        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, idxLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getModuleHandle));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, moduleLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, moduleLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, haveModule));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, modulesLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, idxLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.CreateLdcI4(loadLibrarySearchSystem32));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, loadLibraryEx));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, moduleLocal));

        body.Instructions.Add(haveModule);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, nextIter));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, moduleLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, stringEmitter.Emit("MiniDumpWriteDump")));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getProcAddress));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, procLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, nextIter));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        InlineStringEmitter.EmitSplitInt32(body, 0x40);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, nextIter));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, patchKindLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, patchX86));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, patchKindLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, patchX64));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, patchArm64));

        // x86 (__stdcall 7 args = 28 bytes): 31 C0 C2 1C 00 + preserve existing bytes 5..7 via atomic WriteInt64
        body.Instructions.Add(patchX86);
        EmitShiftByte64(body, procLocal, 5, 40, readByte);
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        EmitShiftByte64(body, procLocal, 6, 48, readByte);
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        EmitShiftByte64(body, procLocal, 7, 56, readByte);
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, val64Local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, val64Local));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeInt64));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, flushCache));

        // x64: xor eax, eax; ret (31 C0 C3) + preserve existing 4th byte via atomic WriteInt32
        body.Instructions.Add(patchX64);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readByte));
        body.Instructions.Add(Instruction.CreateLdcI4(24));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.CreateLdcI4(0x00C3C031));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, val32Local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, val32Local));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, flushCache));

        // ARM64: mov w0, #0 (0x52800000); ret (0xD65F03C0) via atomic WriteInt64
        body.Instructions.Add(patchArm64);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I8, unchecked((long)0xD65F03C052800000UL)));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeInt64));

        // Flush I-cache so concurrent/subsequent calls observe the patched prologue.
        body.Instructions.Add(flushCache);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, flushInstructionCache));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        // Restore original page protection so pages do not remain RWX.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sizeLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, restoredProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        body.Instructions.Add(nextIter);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, idxLocal));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));

        body.Instructions.Add(ret);
        body.KeepOldMaxStack = true;
        body.MaxStack = 8;
        body.UpdateInstructionOffsets();
        return method;
    }

    private static void EmitShiftByte64(CilBody body, Local procLocal, int offset, int shiftBits, MemberRef readByte)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, procLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(offset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        body.Instructions.Add(Instruction.CreateLdcI4(shiftBits));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
    }

    private static MethodDef CreateWipeMethod(ModuleDef module, TypeDef declaringType, MethodDef virtualProtect, MethodDef neutralize, MethodDef hardenExternal)
    {
        var method = new MethodDefUser(
            "Wipe",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var marshalType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "Marshal");
        var moduleType = FrameworkReferences.Type(module, "System.Reflection", "Module");
        var typeType = FrameworkReferences.Type(module, "System", "Type");
        var runtimeTypeHandle = FrameworkReferences.Type(module, "System", "RuntimeTypeHandle");

        var getTypeFromHandle = new MemberRefUser(module, "GetTypeFromHandle",
            MethodSig.CreateStatic(new ClassSig(typeType), new ValueTypeSig(runtimeTypeHandle)),
            typeType);
        var getModule = new MemberRefUser(module, "get_Module",
            MethodSig.CreateInstance(new ClassSig(moduleType)), typeType);
        var getHinstance = new MemberRefUser(module, "GetHINSTANCE",
            MethodSig.CreateStatic(module.CorLibTypes.IntPtr, new ClassSig(moduleType)), marshalType);
        var readInt32 = new MemberRefUser(module, "ReadInt32",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), marshalType);
        var writeInt32 = new MemberRefUser(module, "WriteInt32",
            MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32, module.CorLibTypes.Int32), marshalType);

        var addrLocal = new Local(module.CorLibTypes.IntPtr);
        var peLocal = new Local(module.CorLibTypes.Int32);
        var oldProtect = new Local(module.CorLibTypes.UInt32);
        var restoredProtect = new Local(module.CorLibTypes.UInt32);
        var protectApplied = new Local(module.CorLibTypes.Boolean);
        var magicLocal = new Local(module.CorLibTypes.Int32);
        var dirBaseLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(addrLocal);
        body.Variables.Add(peLocal);
        body.Variables.Add(oldProtect);
        body.Variables.Add(restoredProtect);
        body.Variables.Add(protectApplied);
        body.Variables.Add(magicLocal);
        body.Variables.Add(dirBaseLocal);

        var tryStart = Instruction.Create(OpCodes.Ldtoken, declaringType);
        var afterTry = Instruction.Create(OpCodes.Ldloc, protectApplied);
        var neutralizeCall = Instruction.Create(OpCodes.Call, neutralize);
        var hardenCall = Instruction.Create(OpCodes.Call, hardenExternal);
        var ret = Instruction.Create(OpCodes.Ret);
        var catchPop = Instruction.Create(OpCodes.Pop);
        var leaveToRestore = Instruction.Create(OpCodes.Leave, afterTry);
        var leaveEnd = Instruction.Create(OpCodes.Leave, neutralizeCall);
        var catchNeutralize = Instruction.Create(OpCodes.Pop);
        var catchHarden = Instruction.Create(OpCodes.Pop);

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getTypeFromHandle));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getModule));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, getHinstance));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, addrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveEnd));

        // Dynamic/emit modules report HINSTANCE -1; skip PE writes, still neutralize dumpers.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveEnd));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addrLocal));
        InlineStringEmitter.EmitSplitInt32(body, 0x1000);
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        InlineStringEmitter.EmitSplitInt32(body, 0x04);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, leaveEnd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, protectApplied));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addrLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0x3C));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, peLocal));

        // Zero DOS MZ signature (dumpers look for it)
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeInt32));

        // Skip optional-header writes when e_lfanew is outside the 0x1000 VirtualProtect window.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(64));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, leaveToRestore));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0xC00));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, leaveToRestore));

        // Magic at optional+0 (e_lfanew+24). 0x20B = PE32+, otherwise PE32 data-directory layout.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addrLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, peLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(24));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readInt32));
        body.Instructions.Add(Instruction.CreateLdcI4(0xFFFF));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, magicLocal));

        body.Instructions.Add(Instruction.CreateLdcI4(96)); // PE32 data directories
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, dirBaseLocal));
        var usePe32Dirs = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, magicLocal));
        InlineStringEmitter.EmitSplitInt32(body, 0x20B);
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, usePe32Dirs));
        body.Instructions.Add(Instruction.CreateLdcI4(112)); // PE32+ data directories
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, dirBaseLocal));
        body.Instructions.Add(usePe32Dirs);

        // PE\0\0 signature (pe + 0) and COFF TimeDateStamp / symbol metadata (pe + 8, +12, +16);
        // preserve Machine (+4), NumberOfSections (+6), SizeOfOptionalHeader (+20), Characteristics (+22),
        // OptionalHeader magic, Section Headers (for .pdata unwinding), and CLR header.
        EmitWriteZero(body, addrLocal, peLocal, 0, writeInt32);
        EmitWriteZero(body, addrLocal, peLocal, 8, writeInt32);
        EmitWriteZero(body, addrLocal, peLocal, 12, writeInt32);
        EmitWriteZero(body, addrLocal, peLocal, 16, writeInt32);

        // Optional-header CheckSum is at +64 for both PE32 and PE32+.
        EmitWriteZero(body, addrLocal, peLocal, 24 + 64, writeInt32);

        // Import directory RVA/Size (data directory 1)
        EmitWriteZeroAtDir(body, addrLocal, peLocal, dirBaseLocal, 8, writeInt32);
        EmitWriteZeroAtDir(body, addrLocal, peLocal, dirBaseLocal, 12, writeInt32);

        // Debug directory RVA/Size (data directory 6)
        EmitWriteZeroAtDir(body, addrLocal, peLocal, dirBaseLocal, 48, writeInt32);
        EmitWriteZeroAtDir(body, addrLocal, peLocal, dirBaseLocal, 52, writeInt32);

        // IAT RVA (data directory 12)
        EmitWriteZeroAtDir(body, addrLocal, peLocal, dirBaseLocal, 96, writeInt32);
        body.Instructions.Add(leaveToRestore);
        body.Instructions.Add(leaveEnd);

        body.Instructions.Add(catchPop);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterTry));

        // Restore original PE-header page protection before continuing so the page does not stay RWX.
        body.Instructions.Add(afterTry);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, neutralizeCall));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addrLocal));
        InlineStringEmitter.EmitSplitInt32(body, 0x1000);
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, restoredProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        // NeutralizeDumpers loads dbghelp and RuntimeInformation. A missing library or
        // architecture helper must not fail the module initializer. The call still runs
        // after the PE wipe, including when that wipe leaves early.
        body.Instructions.Add(neutralizeCall);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, hardenCall));
        body.Instructions.Add(catchNeutralize);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, hardenCall));

        // HardenExternalAccess applies a restrictive Windows process DACL (blocking non-elevated
        // OpenProcess(PROCESS_VM_READ)) and disables WER crash-dump dialogs. Swallows any failure.
        body.Instructions.Add(hardenCall);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, ret));
        body.Instructions.Add(catchHarden);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, ret));
        body.Instructions.Add(ret);

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchPop,
            HandlerStart = catchPop,
            HandlerEnd = afterTry,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = neutralizeCall,
            TryEnd = catchNeutralize,
            HandlerStart = catchNeutralize,
            HandlerEnd = hardenCall,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = hardenCall,
            TryEnd = catchHarden,
            HandlerStart = catchHarden,
            HandlerEnd = ret,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    private static void EmitWriteZero(
        CilBody body, Local addr, Local pe, int offsetFromPe, MemberRef writeInt32)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, pe));
        body.Instructions.Add(Instruction.CreateLdcI4(offsetFromPe));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeInt32));
    }

    private static void EmitWriteZeroAtDir(
        CilBody body, Local addr, Local pe, Local dirBase, int dirOffset, MemberRef writeInt32)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, pe));
        body.Instructions.Add(Instruction.CreateLdcI4(24));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, dirBase));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.CreateLdcI4(dirOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, writeInt32));
    }

}
