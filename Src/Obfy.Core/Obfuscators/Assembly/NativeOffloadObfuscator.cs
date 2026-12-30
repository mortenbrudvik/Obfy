using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.NativeOffload;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Opt-in experimental pre-JIT native offloading pass for eligible pure static primitive leaf methods.
/// Compiles each eligible method ahead of time for Win64, SysV AMD64, and/or ARM64 (AAPCS64) ABIs,
/// stores the blobs encrypted inside a <c>HasFieldRVA</c> buffer, maps the host-ABI blob into strict
/// <c>W^X</c> memory (<c>RW</c> then <c>RX</c>) at runtime, and replaces each IL body with an unmanaged
/// <c>calli</c> stub.
/// </summary>
public class NativeOffloadObfuscator : IObfuscator
{
    private const int CodeAlignment = 16;
    private const int KeySize = 32;

    private readonly ILogger<NativeOffloadObfuscator> _logger;

    public NativeOffloadObfuscator(ILogger<NativeOffloadObfuscator> logger)
    {
        _logger = logger;
    }

    public string Name => "NativeOffload";

    public int Priority => (int)ObfuscationPhase.NativeOffload;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) => IsActive(settings);

    internal static bool IsActive(ObfySettings settings) =>
        settings.Protection.NativeOffload && RuntimeProfileGating.AllowsPeMutation(settings.RuntimeProfile);

    internal static HashSet<MethodDef> SelectEligibleSet(PipelineContext context)
    {
        if (!IsActive(context.Settings) || context.Module is not { } module)
            return new HashSet<MethodDef>();

        if (context.NativeOffloadEligibleMethods is { } cached)
            return cached;

        var eligible = new HashSet<MethodDef>();
        var attributedOnly = context.Settings.Protection.NativeOffloadTargetMode == ProtectionTargetMode.AttributedOnly;
        foreach (var type in module.GetTypes())
        {
            if (type.IsGlobalModuleType || RuntimeInjection.IsInjectedHelper(context, type))
                continue;
            if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.NativeOffload, context.Warnings))
                continue;

            foreach (var method in type.Methods)
            {
                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.NativeOffload, context.Warnings))
                    continue;
                if (attributedOnly && !ObfuscationAttributeRules.HasExplicitInclude(method, ObfuscationFeature.NativeOffload, context.Settings))
                    continue;

                if (IlToX64Compiler.CheckEligibility(method, module).Eligible)
                    eligible.Add(method);
            }
        }

        context.NativeOffloadEligibleMethods = eligible;
        return eligible;
    }

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var stats = new ObfuscationStatistics();

        try
        {
            var targetAbi = context.Settings.Protection.NativeOffloadAbi;
            var emitWin64 = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.Win64;
            var emitSysV = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.SysVAmd64;
            var emitArm64 = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.Arm64;

            var attributeWarnings = context.NativeOffloadEligibleMethods is not null ? null : context.Warnings;
            var attributedOnly = context.Settings.Protection.NativeOffloadTargetMode == ProtectionTargetMode.AttributedOnly;
            var compiled = new List<(MethodDef Method, byte[] Win64, byte[] SysV, byte[] Arm64, bool HasDivRem)>();
            foreach (var type in module.GetTypes())
            {
                if (type.IsGlobalModuleType || RuntimeInjection.IsInjectedHelper(context, type))
                    continue;
                if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.NativeOffload, attributeWarnings))
                    continue;

                foreach (var method in type.Methods)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.NativeOffload, attributeWarnings))
                        continue;
                    if (attributedOnly && !ObfuscationAttributeRules.HasExplicitInclude(method, ObfuscationFeature.NativeOffload, context.Settings))
                        continue;

                    if (!IlToX64Compiler.TryVerify(method, module, out var plan, out var skipReason))
                    {
                        if (skipReason is not ("no IL body" or "instance method" or "special or constructor method"))
                            context.SkippedItems.Add(SkippedItem.UnsupportedMethod(method.FullName, skipReason ?? "not eligible for native offload"));
                        continue;
                    }

                    var win64Code = emitWin64 ? IlToX64Compiler.Emit(plan!, NativeAbi.Win64) : Array.Empty<byte>();
                    var sysvCode = emitSysV ? IlToX64Compiler.Emit(plan!, NativeAbi.SysVAmd64) : Array.Empty<byte>();
                    var arm64Code = emitArm64 ? IlToArm64Compiler.Emit(plan!) : Array.Empty<byte>();

                    compiled.Add((method, win64Code, sysvCode, arm64Code, plan!.HasDivRem));
                }
            }

            if (compiled.Count == 0)
            {
                const string unused = "Native offloading was enabled but no eligible pure primitive leaf methods were found.";
                context.Warnings.Add(unused);
                _logger.LogWarning("{Warning}", unused);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            var win64Offsets = emitWin64 ? new int[compiled.Count] : Array.Empty<int>();
            var sysvOffsets = emitSysV ? new int[compiled.Count] : Array.Empty<int>();
            var arm64Offsets = emitArm64 ? new int[compiled.Count] : Array.Empty<int>();
            var win64Blob = emitWin64 ? PackCodeBlob(compiled.ConvertAll(static c => c.Win64), win64Offsets, isArm64: false) : Array.Empty<byte>();
            var sysvBlob = emitSysV ? PackCodeBlob(compiled.ConvertAll(static c => c.SysV), sysvOffsets, isArm64: false) : Array.Empty<byte>();
            var arm64Blob = emitArm64 ? PackCodeBlob(compiled.ConvertAll(static c => c.Arm64), arm64Offsets, isArm64: true) : Array.Empty<byte>();

            var combined = new byte[win64Blob.Length + sysvBlob.Length + arm64Blob.Length];
            var copyOff = 0;
            if (win64Blob.Length > 0)
            {
                Buffer.BlockCopy(win64Blob, 0, combined, copyOff, win64Blob.Length);
                copyOff += win64Blob.Length;
            }
            if (sysvBlob.Length > 0)
            {
                Buffer.BlockCopy(sysvBlob, 0, combined, copyOff, sysvBlob.Length);
                copyOff += sysvBlob.Length;
            }
            if (arm64Blob.Length > 0)
            {
                Buffer.BlockCopy(arm64Blob, 0, combined, copyOff, arm64Blob.Length);
            }

            var key = ObfyRandom.GetBytes(KeySize);
            var win64Hash = emitWin64 ? SHA256.HashData(win64Blob) : Array.Empty<byte>();
            var sysvHash = emitSysV ? SHA256.HashData(sysvBlob) : Array.Empty<byte>();
            var arm64Hash = emitArm64 ? SHA256.HashData(arm64Blob) : Array.Empty<byte>();
            var abiCount = (emitWin64 ? 1 : 0) + (emitSysV ? 1 : 0) + (emitArm64 ? 1 : 0);
            var maskedHashes = new byte[KeySize * abiCount];
            byte[] encryptedBlob;
            try
            {
                var hashCursor = 0;
                if (emitWin64)
                {
                    for (var i = 0; i < KeySize; i++)
                        maskedHashes[hashCursor + i] = (byte)(win64Hash[i] ^ key[i]);
                    hashCursor += KeySize;
                }
                if (emitSysV)
                {
                    for (var i = 0; i < KeySize; i++)
                        maskedHashes[hashCursor + i] = (byte)(sysvHash[i] ^ key[i]);
                    hashCursor += KeySize;
                }
                if (emitArm64)
                {
                    for (var i = 0; i < KeySize; i++)
                        maskedHashes[hashCursor + i] = (byte)(arm64Hash[i] ^ key[i]);
                }

                encryptedBlob = EncryptionHelper.EncryptBytesSaltedXor(combined, key);

                // AntiTamper runs at priority 22 before NativeOffload (23), so bind directly to UnmaskKey when active.
                MethodDef? bridgeUnmaskMethod = null;
                byte[]? bridgeSecret = null;
                if (context.IntegrityBridgeSecret is { Length: 32 } secret &&
                    FindAntiTamperUnmaskMethod(module) is { } unmask)
                {
                    bridgeUnmaskMethod = unmask;
                    bridgeSecret = secret;
                }

                var embeddedKey = DecryptorIl.MaskKey(key, bridgeSecret);
                var helperType = InjectRuntimeHelper(
                    module,
                    targetAbi,
                    encryptedBlob,
                    maskedHashes,
                    win64Blob.Length,
                    sysvBlob.Length,
                    arm64Blob.Length,
                    win64Offsets,
                    sysvOffsets,
                    arm64Offsets,
                    embeddedKey,
                    bridgeUnmaskMethod,
                    out var fnsField);

                RuntimeInjection.AddType(
                    context,
                    helperType,
                    new RuntimeHelperOptions
                    {
                        FlattenControlFlow = false,
                        Rename = true,
                        EncryptIl = false
                    });

                for (var i = 0; i < compiled.Count; i++)
                {
                    ReplaceWithCalliStub(module, compiled[i].Method, fnsField, i, compiled[i].HasDivRem);
                    context.OffloadedNativeMethods.Add(compiled[i].Method);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(win64Hash);
                CryptographicOperations.ZeroMemory(sysvHash);
                CryptographicOperations.ZeroMemory(arm64Hash);
                CryptographicOperations.ZeroMemory(combined);
            }

            stats.ProtectionsApplied = compiled.Count;
            _logger.LogInformation("Offloaded {Count} leaf methods to pre-JIT native code ({Abi})", compiled.Count, targetAbi);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Native offloading failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Native offloading failed: {ex.Message}", ex));
        }
    }

    private static byte[] PackCodeBlob(IReadOnlyList<byte[]> functions, int[] offsets, bool isArm64)
    {
        var total = 0;
        for (var i = 0; i < functions.Count; i++)
        {
            offsets[i] = total;
            total += (functions[i].Length + (CodeAlignment - 1)) & ~(CodeAlignment - 1);
        }

        var blob = new byte[total];
        if (isArm64)
        {
            // Fill padding with AArch64 BRK #0 (0xD4200000 little-endian: 00 00 20 D4).
            for (var i = 0; i + 3 < blob.Length; i += 4)
            {
                blob[i] = 0x00;
                blob[i + 1] = 0x00;
                blob[i + 2] = 0x20;
                blob[i + 3] = 0xD4;
            }
        }
        else
        {
            Array.Fill(blob, (byte)0xCC);
        }

        for (var i = 0; i < functions.Count; i++)
            Buffer.BlockCopy(functions[i], 0, blob, offsets[i], functions[i].Length);

        return blob;
    }

    private static TypeSig ToBlittableNativeSig(ModuleDef module, TypeSig sig)
    {
        var stripped = sig.RemovePinnedAndModifiers() ?? sig;
        if (stripped is ByRefSig or PtrSig)
            return module.CorLibTypes.IntPtr;
        return stripped.ElementType switch
        {
            ElementType.Char => module.CorLibTypes.UInt16,
            ElementType.Boolean => module.CorLibTypes.Byte,
            _ => sig
        };
    }

    private static void EmitNativeCallArgs(CilBody body, MethodDef method, MethodSig origSig)
    {
        for (var i = 0; i < origSig.Params.Count; i++)
        {
            var paramSig = origSig.Params[i].RemovePinnedAndModifiers();
            if (paramSig is ByRefSig)
            {
                // Pin managed ref/out parameter across unmanaged calli so GC cannot relocate target.
                var pinnedLocal = new Local(new PinnedSig(origSig.Params[i]));
                body.Variables.Add(pinnedLocal);
                body.InitLocals = true;
                body.Instructions.Add(CreateLdarg(method.Parameters[i], i));
                body.Instructions.Add(Instruction.Create(OpCodes.Stloc, pinnedLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, pinnedLocal));
                body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
            }
            else
            {
                body.Instructions.Add(CreateLdarg(method.Parameters[i], i));
            }
        }
    }

    private static void ReplaceWithCalliStub(
        ModuleDef module,
        MethodDef method,
        FieldDef fnsField,
        int index,
        bool hasDivRem)
    {
        var origSig = method.MethodSig;
        var callParams = new List<TypeSig>(origSig.Params.Count + (hasDivRem ? 1 : 0));
        for (var i = 0; i < origSig.Params.Count; i++)
            callParams.Add(ToBlittableNativeSig(module, origSig.Params[i]));
        if (hasDivRem)
            callParams.Add(module.CorLibTypes.IntPtr);
        var callRetType = ToBlittableNativeSig(module, origSig.RetType);
        var callSig = new MethodSig(CallingConvention.C, 0, callRetType, callParams);

        var body = new CilBody
        {
            InitLocals = hasDivRem,
            KeepOldMaxStack = false,
            MaxStack = (ushort)Math.Max(callParams.Count + 2, 8)
        };

        if (!hasDivRem)
        {
            EmitNativeCallArgs(body, method, origSig);

            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, fnsField));
            body.Instructions.Add(Instruction.CreateLdcI4(index));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I));
            body.Instructions.Add(Instruction.Create(OpCodes.Calli, callSig));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            body.UpdateInstructionOffsets();

            method.Body = body;
            method.ImplAttributes = (method.ImplAttributes & ~MethodImplAttributes.AggressiveInlining) | MethodImplAttributes.NoInlining;
            return;
        }

        var faultLocal = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(faultLocal);

        var isVoid = origSig.RetType.RemovePinnedAndModifiers()?.ElementType == ElementType.Void;
        Local? resultLocal = null;
        if (!isVoid)
        {
            resultLocal = new Local(origSig.RetType);
            body.Variables.Add(resultLocal);
        }

        EmitNativeCallArgs(body, method, origSig);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca_S, faultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, fnsField));
        body.Instructions.Add(Instruction.CreateLdcI4(index));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Calli, callSig));
        if (resultLocal is not null)
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, resultLocal));

        var checkOverflow = Instruction.Create(OpCodes.Ldloc, faultLocal);
        var okRet = resultLocal is not null
            ? Instruction.Create(OpCodes.Ldloc, resultLocal)
            : Instruction.Create(OpCodes.Ret);

        var divByZeroType = FrameworkReferences.Type(module, "System", "DivideByZeroException");
        var overflowType = FrameworkReferences.Type(module, "System", "OverflowException");
        var divByZeroCtor = new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), divByZeroType);
        var overflowCtor = new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), overflowType);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, faultLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un_S, checkOverflow));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, divByZeroCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        body.Instructions.Add(checkOverflow);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un_S, okRet));
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, overflowCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));

        body.Instructions.Add(okRet);
        if (resultLocal is not null)
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.SimplifyBranches();
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();

        method.Body = body;
        method.ImplAttributes = (method.ImplAttributes & ~MethodImplAttributes.AggressiveInlining) | MethodImplAttributes.NoInlining;
    }

    private static Instruction CreateLdarg(Parameter parameter, int index) => index switch
    {
        0 => Instruction.Create(OpCodes.Ldarg_0),
        1 => Instruction.Create(OpCodes.Ldarg_1),
        2 => Instruction.Create(OpCodes.Ldarg_2),
        3 => Instruction.Create(OpCodes.Ldarg_3),
        <= byte.MaxValue => Instruction.Create(OpCodes.Ldarg_S, parameter),
        _ => Instruction.Create(OpCodes.Ldarg, parameter)
    };

    private static MethodDef? FindAntiTamperUnmaskMethod(ModuleDef module)
    {
        foreach (var type in module.Types)
        {
            if (type.Namespace?.String != "Obfy.Runtime" || type.Name?.String != "<AntiTamper>")
                continue;

            var unmask = type.FindMethod("UnmaskKey");
            if (unmask is not null &&
                unmask.IsStatic &&
                unmask.MethodSig?.Params.Count == 1 &&
                unmask.MethodSig.Params[0] is SZArraySig { Next.ElementType: ElementType.U1 })
            {
                return unmask;
            }
        }

        return null;
    }

    private static TypeDef InjectRuntimeHelper(
        ModuleDef module,
        NativeOffloadAbi targetAbi,
        byte[] encryptedBlob,
        byte[] maskedHashes,
        int win64Len,
        int sysvLen,
        int arm64Len,
        int[] win64Offsets,
        int[] sysvOffsets,
        int[] arm64Offsets,
        byte[] embeddedKey,
        MethodDef? bridgeUnmaskMethod,
        out FieldDef fnsField)
    {
        var emitWin64 = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.Win64;
        var emitSysV = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.SysVAmd64;
        var emitArm64 = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.Arm64;
        var needKernel32 = emitWin64 || emitArm64;
        var needLibc = emitSysV || emitArm64;

        // Clear BeforeFieldInit so CLR executes .cctor deterministically before any thread reads _fns.
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<NativeOffload>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        var blobType = new TypeDefUser(
            "Obfy.Runtime",
            "<NativeOffloadBlob>",
            FrameworkReferences.Type(module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            ClassLayout = new ClassLayoutUser(1, (uint)encryptedBlob.Length)
        };
        typeDef.NestedTypes.Add(blobType);

        var blobField = new FieldDefUser(
            "_blob",
            new FieldSig(new ValueTypeSig(blobType)),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = encryptedBlob
        };
        typeDef.Fields.Add(blobField);

        var hashBlobType = new TypeDefUser(
            "Obfy.Runtime",
            "<NativeOffloadHashBlob>",
            FrameworkReferences.Type(module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            ClassLayout = new ClassLayoutUser(1, (uint)maskedHashes.Length)
        };
        typeDef.NestedTypes.Add(hashBlobType);

        var hashBlobField = new FieldDefUser(
            "_h",
            new FieldSig(new ValueTypeSig(hashBlobType)),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = maskedHashes
        };
        typeDef.Fields.Add(hashBlobField);

        var keyField = new FieldDefUser(
            "_k",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        typeDef.Fields.Add(keyField);

        fnsField = new FieldDefUser(
            "_fns",
            new FieldSig(new SZArraySig(module.CorLibTypes.IntPtr)),
            FieldAttributes.Assembly | FieldAttributes.Static);
        typeDef.Fields.Add(fnsField);

        MethodDef? virtualAlloc = null;
        MethodDef? virtualProtect = null;
        MethodDef? virtualFree = null;
        MethodDef? getCurrentProcess = null;
        MethodDef? flushInstructionCache = null;
        if (needKernel32)
        {
            virtualAlloc = CreateKernel32PInvoke(
                module,
                "VirtualAlloc",
                MethodSig.CreateStatic(
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.UIntPtr,
                    module.CorLibTypes.UInt32,
                    module.CorLibTypes.UInt32));
            virtualProtect = CreateKernel32PInvoke(
                module,
                "VirtualProtect",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Boolean,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.UIntPtr,
                    module.CorLibTypes.UInt32,
                    new ByRefSig(module.CorLibTypes.UInt32)));
            virtualFree = CreateKernel32PInvoke(
                module,
                "VirtualFree",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Boolean,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.UIntPtr,
                    module.CorLibTypes.UInt32));
            getCurrentProcess = CreateKernel32PInvoke(
                module,
                "GetCurrentProcess",
                MethodSig.CreateStatic(module.CorLibTypes.IntPtr));
            flushInstructionCache = CreateKernel32PInvoke(
                module,
                "FlushInstructionCache",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Boolean,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.UIntPtr));
            typeDef.Methods.Add(virtualAlloc);
            typeDef.Methods.Add(virtualProtect);
            typeDef.Methods.Add(virtualFree);
            typeDef.Methods.Add(getCurrentProcess);
            typeDef.Methods.Add(flushInstructionCache);
        }

        MethodDef? mmap = null;
        MethodDef? mprotect = null;
        MethodDef? munmap = null;
        MethodDef? sysIcacheInvalidate = null;
        if (needLibc)
        {
            mmap = CreateLibcPInvoke(
                module,
                "mmap",
                MethodSig.CreateStatic(
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.UIntPtr,
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.IntPtr));
            mprotect = CreateLibcPInvoke(
                module,
                "mprotect",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.UIntPtr,
                    module.CorLibTypes.Int32));
            munmap = CreateLibcPInvoke(
                module,
                "munmap",
                MethodSig.CreateStatic(
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.IntPtr,
                    module.CorLibTypes.UIntPtr));
            typeDef.Methods.Add(mmap);
            typeDef.Methods.Add(mprotect);
            typeDef.Methods.Add(munmap);

            if (emitArm64)
            {
                sysIcacheInvalidate = CreateLibcPInvoke(
                    module,
                    "sys_icache_invalidate",
                    MethodSig.CreateStatic(
                        module.CorLibTypes.Void,
                        module.CorLibTypes.IntPtr,
                        module.CorLibTypes.UIntPtr));
                typeDef.Methods.Add(sysIcacheInvalidate);
            }
        }

        var stringEmitter = new InlineStringEmitter(module, typeDef);
        var initMethod = CreateInitMethod(
            module,
            targetAbi,
            blobField,
            hashBlobField,
            keyField,
            fnsField,
            win64Len,
            sysvLen,
            arm64Len,
            win64Offsets,
            sysvOffsets,
            arm64Offsets,
            virtualAlloc,
            virtualProtect,
            virtualFree,
            getCurrentProcess,
            flushInstructionCache,
            mmap,
            mprotect,
            munmap,
            sysIcacheInvalidate,
            stringEmitter);
        typeDef.Methods.Add(initMethod);

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody { InitLocals = true, KeepOldMaxStack = false };
        DecryptorIl.EmitEncodedKey(cctorBody, module, keyField, embeddedKey);
        if (bridgeUnmaskMethod is not null)
        {
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
            cctorBody.Instructions.Add(Instruction.Create(OpCodes.Call, bridgeUnmaskMethod));
        }
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Call, initMethod));
        cctorBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctorBody.SimplifyBranches();
        cctorBody.OptimizeBranches();
        cctorBody.UpdateInstructionOffsets();
        cctor.Body = cctorBody;
        typeDef.Methods.Add(cctor);

        return typeDef;
    }

    private static MethodDef CreateKernel32PInvoke(ModuleDef module, string name, MethodSig sig) =>
        new MethodDefUser(
            name,
            sig,
            MethodImplAttributes.PreserveSig,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PinvokeImpl)
        {
            ImplMap = new ImplMapUser(
                new ModuleRefUser(module, "kernel32.dll"),
                name,
                PInvokeAttributes.SupportsLastError | PInvokeAttributes.CallConvWinapi | PInvokeAttributes.NoMangle)
        };

    private static MethodDef CreateLibcPInvoke(ModuleDef module, string name, MethodSig sig) =>
        new MethodDefUser(
            name,
            sig,
            MethodImplAttributes.PreserveSig,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PinvokeImpl)
        {
            ImplMap = new ImplMapUser(
                new ModuleRefUser(module, "libc"),
                name,
                PInvokeAttributes.CallConvCdecl | PInvokeAttributes.NoMangle)
        };

    private static MethodDef CreateInitMethod(
        ModuleDef module,
        NativeOffloadAbi targetAbi,
        FieldDef blobField,
        FieldDef hashBlobField,
        FieldDef keyField,
        FieldDef fnsField,
        int win64Len,
        int sysvLen,
        int arm64Len,
        int[] win64Offsets,
        int[] sysvOffsets,
        int[] arm64Offsets,
        MethodDef? virtualAlloc,
        MethodDef? virtualProtect,
        MethodDef? virtualFree,
        MethodDef? getCurrentProcess,
        MethodDef? flushInstructionCache,
        MethodDef? mmap,
        MethodDef? mprotect,
        MethodDef? munmap,
        MethodDef? sysIcacheInvalidate,
        InlineStringEmitter stringEmitter)
    {
        var emitWin64 = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.Win64;
        var emitSysV = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.SysVAmd64;
        var emitArm64 = targetAbi is NativeOffloadAbi.All or NativeOffloadAbi.Arm64;
        var needKernel32 = emitWin64 || emitArm64;
        var needLibc = emitSysV || emitArm64;
        var fnCount = emitWin64 ? win64Offsets.Length : emitSysV ? sysvOffsets.Length : arm64Offsets.Length;
        var intPtrType = FrameworkReferences.Type(module, "System", "IntPtr");
        var envType = FrameworkReferences.Type(module, "System", "Environment");
        var osType = FrameworkReferences.Type(module, "System", "OperatingSystem");
        var platformIdType = FrameworkReferences.Type(module, "System", "PlatformID");
        var marshalType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "Marshal");
        var arrayType = FrameworkReferences.Type(module, "System", "Array");
        var pnsType = FrameworkReferences.Type(module, "System", "PlatformNotSupportedException");
        var invalidOpType = FrameworkReferences.Type(module, "System", "InvalidOperationException");
        var sha256Type = FrameworkReferences.Type(module, "System.Security.Cryptography", "SHA256");
        var disposableType = FrameworkReferences.Type(module, "System", "IDisposable");
        var byteArraySig = new SZArraySig(module.CorLibTypes.Byte);

        var getPtrSize = new MemberRefUser(
            module, "get_Size", MethodSig.CreateStatic(module.CorLibTypes.Int32), intPtrType);
        var intPtrAdd = new MemberRefUser(
            module, "Add", MethodSig.CreateStatic(module.CorLibTypes.IntPtr, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), intPtrType);
        var getOsVersion = new MemberRefUser(
            module, "get_OSVersion", MethodSig.CreateStatic(new ClassSig(osType)), envType);
        var getPlatform = new MemberRefUser(
            module, "get_Platform", MethodSig.CreateInstance(new ValueTypeSig(platformIdType)), osType);
        var readByte = new MemberRefUser(
            module, "ReadByte", MethodSig.CreateStatic(module.CorLibTypes.Byte, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), marshalType);
        var writeByte = new MemberRefUser(
            module, "WriteByte", MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32, module.CorLibTypes.Byte), marshalType);
        var marshalCopy = new MemberRefUser(
            module, "Copy", MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.IntPtr, byteArraySig, module.CorLibTypes.Int32, module.CorLibTypes.Int32), marshalType);
        var arrayClear = new MemberRefUser(
            module, "Clear", MethodSig.CreateStatic(module.CorLibTypes.Void, new ClassSig(arrayType), module.CorLibTypes.Int32, module.CorLibTypes.Int32), arrayType);
        var sha256Create = new MemberRefUser(
            module, "Create", MethodSig.CreateStatic(new ClassSig(sha256Type)), sha256Type);
        var computeHash = new MemberRefUser(
            module, "ComputeHash", MethodSig.CreateInstance(byteArraySig, byteArraySig, module.CorLibTypes.Int32, module.CorLibTypes.Int32), sha256Type);
        var dispose = new MemberRefUser(
            module, "Dispose", MethodSig.CreateInstance(module.CorLibTypes.Void), disposableType);
        var pnsCtor = new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), pnsType);
        var invalidOpCtor = new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), invalidOpType);
        var invalidOpDefaultCtor = new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), invalidOpType);

        var msgUnsupported = stringEmitter.Emit("Native offloading requires a supported 64-bit x64 or ARM64 runtime.");
        var msgAllocFailed = stringEmitter.Emit("Native offloading failed to allocate executable memory.");
        var msgProtectFailed = stringEmitter.Emit("Native offloading failed to enforce W^X memory protection.");
        var msgKeyMissing = stringEmitter.Emit("Native offloading key buffer is unavailable.");

        var method = new MethodDefUser(
            "Init",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true, KeepOldMaxStack = false };
        method.Body = body;
        var ins = body.Instructions;

        var isWindows = new Local(module.CorLibTypes.Boolean);
        var isOsx = new Local(module.CorLibTypes.Boolean);
        var procArch = new Local(module.CorLibTypes.Int32);
        var abiKind = new Local(module.CorLibTypes.Int32); // 0 = Win64, 1 = SysV, 2 = Arm64
        var codeLen = new Local(module.CorLibTypes.Int32);
        var decryptLimit = new Local(module.CorLibTypes.Int32);
        var writeStart = new Local(module.CorLibTypes.Int32);
        var mem = new Local(module.CorLibTypes.IntPtr);
        var committed = new Local(module.CorLibTypes.Boolean);
        var keyLocal = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var keyLen = new Local(module.CorLibTypes.Int32);
        var blobPtr = new Local(module.CorLibTypes.IntPtr);
        var state = new Local(module.CorLibTypes.UInt32);
        var iLocal = new Local(module.CorLibTypes.Int32);
        var k0 = new Local(module.CorLibTypes.UInt32);
        var saltByte = new Local(module.CorLibTypes.UInt32);
        var k1 = new Local(module.CorLibTypes.UInt32);
        var oldProt = new Local(module.CorLibTypes.UInt32);
        var fnsLocal = new Local(new SZArraySig(module.CorLibTypes.IntPtr));
        var tmpCode = new Local(byteArraySig);
        var shaLocal = new Local(new ClassSig(sha256Type));
        var actualHash = new Local(byteArraySig);
        var hashPtr = new Local(module.CorLibTypes.IntPtr);
        var hashOff = new Local(module.CorLibTypes.Int32);
        var hashDiff = new Local(module.CorLibTypes.Int32);

        body.Variables.Add(isWindows);
        body.Variables.Add(isOsx);
        body.Variables.Add(procArch);
        body.Variables.Add(abiKind);
        body.Variables.Add(codeLen);
        body.Variables.Add(decryptLimit);
        body.Variables.Add(writeStart);
        body.Variables.Add(mem);
        body.Variables.Add(committed);
        body.Variables.Add(keyLocal);
        body.Variables.Add(keyLen);
        body.Variables.Add(blobPtr);
        body.Variables.Add(state);
        body.Variables.Add(iLocal);
        body.Variables.Add(k0);
        body.Variables.Add(saltByte);
        body.Variables.Add(k1);
        body.Variables.Add(oldProt);
        body.Variables.Add(fnsLocal);
        body.Variables.Add(tmpCode);
        body.Variables.Add(shaLocal);
        body.Variables.Add(actualHash);
        body.Variables.Add(hashPtr);
        body.Variables.Add(hashOff);
        body.Variables.Add(hashDiff);

        // Require 64-bit runtime and select ABI (0 = Win64, 1 = SysV, 2 = Arm64).
        var throwArch = Instruction.Create(OpCodes.Call, msgUnsupported);
        var abiSelected = Instruction.Create(OpCodes.Nop);

        ins.Add(Instruction.Create(OpCodes.Call, getPtrSize));
        ins.Add(Instruction.CreateLdcI4(8));
        ins.Add(Instruction.Create(OpCodes.Bne_Un, throwArch));

        // isWindows = Environment.OSVersion.Platform == PlatformID.Win32NT (2)
        ins.Add(Instruction.Create(OpCodes.Call, getOsVersion));
        ins.Add(Instruction.Create(OpCodes.Callvirt, getPlatform));
        ins.Add(Instruction.CreateLdcI4(2));
        ins.Add(Instruction.Create(OpCodes.Ceq));
        ins.Add(Instruction.Create(OpCodes.Stloc, isWindows));

        if (FrameworkReferences.SupportsRuntimeInformation(module))
        {
            var riType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "RuntimeInformation");
            var archType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "Architecture");
            var osPlatformType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "OSPlatform");
            var getProcessArch = new MemberRefUser(
                module, "get_ProcessArchitecture", MethodSig.CreateStatic(new ValueTypeSig(archType)), riType);
            var isOsPlatform = new MemberRefUser(
                module, "IsOSPlatform", MethodSig.CreateStatic(module.CorLibTypes.Boolean, new ValueTypeSig(osPlatformType)), riType);
            var getOsx = new MemberRefUser(
                module, "get_OSX", MethodSig.CreateStatic(new ValueTypeSig(osPlatformType)), osPlatformType);

            // isOsx = !isWindows && RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            var setOsxFalse = Instruction.Create(OpCodes.Ldc_I4_0);
            var afterOsx = Instruction.Create(OpCodes.Nop);
            ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
            ins.Add(Instruction.Create(OpCodes.Brtrue, setOsxFalse));
            ins.Add(Instruction.Create(OpCodes.Call, getOsx));
            ins.Add(Instruction.Create(OpCodes.Call, isOsPlatform));
            ins.Add(Instruction.Create(OpCodes.Stloc, isOsx));
            ins.Add(Instruction.Create(OpCodes.Br, afterOsx));
            ins.Add(setOsxFalse);
            ins.Add(Instruction.Create(OpCodes.Stloc, isOsx));
            ins.Add(afterOsx);

            ins.Add(Instruction.Create(OpCodes.Call, getProcessArch));
            ins.Add(Instruction.Create(OpCodes.Stloc, procArch));

            var checkArm64 = Instruction.Create(OpCodes.Ldloc, procArch);
            if (emitWin64 || emitSysV)
            {
                ins.Add(Instruction.Create(OpCodes.Ldloc, procArch));
                ins.Add(Instruction.CreateLdcI4(1)); // Architecture.X64 == 1
                ins.Add(Instruction.Create(OpCodes.Bne_Un, checkArm64));

                if (emitWin64 && emitSysV)
                {
                    var selectSysV = Instruction.Create(OpCodes.Ldc_I4_1);
                    ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
                    ins.Add(Instruction.Create(OpCodes.Brfalse, selectSysV));
                    ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                    ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                    ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
                    ins.Add(selectSysV);
                    ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                    ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
                }
                else if (emitWin64)
                {
                    ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
                    ins.Add(Instruction.Create(OpCodes.Brfalse, throwArch));
                    ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                    ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                    ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
                }
                else
                {
                    ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
                    ins.Add(Instruction.Create(OpCodes.Brtrue, throwArch));
                    ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                    ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                    ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
                }
            }

            ins.Add(checkArm64);
            if (emitArm64)
            {
                ins.Add(Instruction.CreateLdcI4(3)); // Architecture.Arm64 == 3
                ins.Add(Instruction.Create(OpCodes.Bne_Un, throwArch));
                ins.Add(Instruction.Create(OpCodes.Ldc_I4_2));
                ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
            }
            else
            {
                ins.Add(Instruction.Create(OpCodes.Pop));
                ins.Add(Instruction.Create(OpCodes.Br, throwArch));
            }
        }
        else
        {
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, isOsx));

            if (emitWin64 && emitSysV)
            {
                var selectSysV = Instruction.Create(OpCodes.Ldc_I4_1);
                ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
                ins.Add(Instruction.Create(OpCodes.Brfalse, selectSysV));
                ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
                ins.Add(selectSysV);
                ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
            }
            else if (emitWin64)
            {
                ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
                ins.Add(Instruction.Create(OpCodes.Brfalse, throwArch));
                ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
            }
            else if (emitSysV)
            {
                ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
                ins.Add(Instruction.Create(OpCodes.Brtrue, throwArch));
                ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                ins.Add(Instruction.Create(OpCodes.Stloc, abiKind));
                ins.Add(Instruction.Create(OpCodes.Br, abiSelected));
            }
            else
            {
                ins.Add(Instruction.Create(OpCodes.Br, throwArch));
            }
        }

        ins.Add(throwArch);
        ins.Add(Instruction.Create(OpCodes.Newobj, pnsCtor));
        ins.Add(Instruction.Create(OpCodes.Throw));
        ins.Add(abiSelected);

        // Select platform blob lengths and masked hash offset.
        if (targetAbi == NativeOffloadAbi.All)
        {
            var checkSysV = Instruction.Create(OpCodes.Ldloc, abiKind);
            var toArm64 = Instruction.Create(OpCodes.Nop);
            var afterLens = Instruction.Create(OpCodes.Nop);

            // abiKind == 0 (Win64)
            ins.Add(Instruction.Create(OpCodes.Ldloc, abiKind));
            ins.Add(Instruction.Create(OpCodes.Brtrue, checkSysV));
            InlineStringEmitter.EmitSplitInt32(body, win64Len);
            ins.Add(Instruction.Create(OpCodes.Stloc, codeLen));
            InlineStringEmitter.EmitSplitInt32(body, win64Len);
            ins.Add(Instruction.Create(OpCodes.Stloc, decryptLimit));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, writeStart));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, hashOff));
            ins.Add(Instruction.Create(OpCodes.Br, afterLens));

            // abiKind == 1 (SysV)
            ins.Add(checkSysV);
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            ins.Add(Instruction.Create(OpCodes.Bne_Un, toArm64));
            InlineStringEmitter.EmitSplitInt32(body, sysvLen);
            ins.Add(Instruction.Create(OpCodes.Stloc, codeLen));
            InlineStringEmitter.EmitSplitInt32(body, win64Len + sysvLen);
            ins.Add(Instruction.Create(OpCodes.Stloc, decryptLimit));
            InlineStringEmitter.EmitSplitInt32(body, win64Len);
            ins.Add(Instruction.Create(OpCodes.Stloc, writeStart));
            ins.Add(Instruction.CreateLdcI4(KeySize));
            ins.Add(Instruction.Create(OpCodes.Stloc, hashOff));
            ins.Add(Instruction.Create(OpCodes.Br, afterLens));

            // abiKind == 2 (Arm64)
            ins.Add(toArm64);
            InlineStringEmitter.EmitSplitInt32(body, arm64Len);
            ins.Add(Instruction.Create(OpCodes.Stloc, codeLen));
            InlineStringEmitter.EmitSplitInt32(body, win64Len + sysvLen + arm64Len);
            ins.Add(Instruction.Create(OpCodes.Stloc, decryptLimit));
            InlineStringEmitter.EmitSplitInt32(body, win64Len + sysvLen);
            ins.Add(Instruction.Create(OpCodes.Stloc, writeStart));
            ins.Add(Instruction.CreateLdcI4(KeySize * 2));
            ins.Add(Instruction.Create(OpCodes.Stloc, hashOff));
            ins.Add(afterLens);
        }
        else
        {
            var singleLen = emitWin64 ? win64Len : emitSysV ? sysvLen : arm64Len;
            InlineStringEmitter.EmitSplitInt32(body, singleLen);
            ins.Add(Instruction.Create(OpCodes.Stloc, codeLen));
            InlineStringEmitter.EmitSplitInt32(body, singleLen);
            ins.Add(Instruction.Create(OpCodes.Stloc, decryptLimit));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, writeStart));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Stloc, hashOff));
        }

        // Try block: allocate RW, decrypt directly into RW memory, transition to RX (W^X), populate _fns.
        var tryStart = Instruction.Create(OpCodes.Nop);
        var checkKey = Instruction.Create(OpCodes.Ldsfld, keyField);
        var allocFail = Instruction.Create(OpCodes.Call, msgAllocFailed);

        ins.Add(tryStart);
        if (needKernel32 && needLibc)
        {
            var unixAlloc = Instruction.Create(OpCodes.Ldloc, isOsx);
            ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
            ins.Add(Instruction.Create(OpCodes.Brfalse, unixAlloc));
            EmitWin64Alloc(ins, body, codeLen, mem, virtualAlloc!, allocFail, checkKey);

            ins.Add(unixAlloc);
            EmitUnixAlloc(ins, body, codeLen, mem, mmap!, allocFail, checkKey);
        }
        else if (needKernel32)
        {
            EmitWin64Alloc(ins, body, codeLen, mem, virtualAlloc!, allocFail, checkKey);
        }
        else
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, isOsx));
            EmitUnixAlloc(ins, body, codeLen, mem, mmap!, allocFail, checkKey);
        }

        ins.Add(allocFail);
        ins.Add(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
        ins.Add(Instruction.Create(OpCodes.Throw));

        // Verify _k is present and non-empty.
        var keyOk = Instruction.Create(OpCodes.Ldsflda, blobField);
        var keyMissing = Instruction.Create(OpCodes.Call, msgKeyMissing);
        ins.Add(checkKey);
        ins.Add(Instruction.Create(OpCodes.Stloc, keyLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, keyLocal));
        ins.Add(Instruction.Create(OpCodes.Brfalse, keyMissing));
        ins.Add(Instruction.Create(OpCodes.Ldloc, keyLocal));
        ins.Add(Instruction.Create(OpCodes.Ldlen));
        ins.Add(Instruction.Create(OpCodes.Conv_I4));
        ins.Add(Instruction.Create(OpCodes.Stloc, keyLen));
        ins.Add(Instruction.Create(OpCodes.Ldloc, keyLen));
        ins.Add(Instruction.CreateLdcI4(KeySize));
        ins.Add(Instruction.Create(OpCodes.Beq, keyOk));
        ins.Add(keyMissing);
        ins.Add(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
        ins.Add(Instruction.Create(OpCodes.Throw));

        // blobPtr = (IntPtr)(&_blob); read salt seed0/seed1 (8-byte LE prefix) and init ARX state.
        ins.Add(keyOk);
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Stloc, blobPtr));
        EmitReadLeUInt32(ins, readByte, blobPtr, 0);
        EmitReadLeUInt32(ins, readByte, blobPtr, 4);
        ins.Add(Instruction.Create(OpCodes.Ldc_I4, unchecked((int)0x9E3779B9u)));
        ins.Add(Instruction.Create(OpCodes.Mul));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Stloc, state));

        // ARX salted XOR stream decryption matching EncryptionHelper.EncryptBytesSaltedXor.
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        var loopCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var loopBody = Instruction.Create(OpCodes.Ldloc, keyLocal);
        ins.Add(Instruction.Create(OpCodes.Br, loopCheck));

        ins.Add(loopBody);
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, keyLen));
        ins.Add(Instruction.Create(OpCodes.Rem_Un));
        ins.Add(Instruction.Create(OpCodes.Ldelem_U1));
        ins.Add(Instruction.Create(OpCodes.Stloc, k0));

        ins.Add(Instruction.Create(OpCodes.Ldloc, blobPtr));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_7));
        ins.Add(Instruction.Create(OpCodes.And));
        ins.Add(Instruction.Create(OpCodes.Call, readByte));
        ins.Add(Instruction.Create(OpCodes.Stloc, saltByte));

        ins.Add(Instruction.Create(OpCodes.Ldloc, keyLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, saltByte));
        ins.Add(Instruction.Create(OpCodes.Add));
        ins.Add(Instruction.Create(OpCodes.Ldloc, keyLen));
        ins.Add(Instruction.Create(OpCodes.Rem_Un));
        ins.Add(Instruction.Create(OpCodes.Ldelem_U1));
        ins.Add(Instruction.Create(OpCodes.Stloc, k1));

        // state ^= (k0 + (uint)(i * 0x9E3779B9u)) ^ ((k1 << 16) | saltByte);
        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.Create(OpCodes.Ldloc, k0));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4, unchecked((int)0x9E3779B9u)));
        ins.Add(Instruction.Create(OpCodes.Mul));
        ins.Add(Instruction.Create(OpCodes.Add));
        ins.Add(Instruction.Create(OpCodes.Ldloc, k1));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4, 16));
        ins.Add(Instruction.Create(OpCodes.Shl));
        ins.Add(Instruction.Create(OpCodes.Ldloc, saltByte));
        ins.Add(Instruction.Create(OpCodes.Or));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Stloc, state));

        // state ^= state >> 16; state *= 0x85EBCA6Bu; state ^= state >> 13; state *= 0xC2B2AE35u; state ^= state >> 16;
        EmitMurmurMix(ins, state);

        var skipWrite = Instruction.Create(OpCodes.Ldloc, iLocal);
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, writeStart));
        ins.Add(Instruction.Create(OpCodes.Blt, skipWrite));

        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, writeStart));
        ins.Add(Instruction.Create(OpCodes.Sub));
        ins.Add(Instruction.Create(OpCodes.Ldloc, blobPtr));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        ins.Add(Instruction.Create(OpCodes.Add));
        ins.Add(Instruction.Create(OpCodes.Call, readByte));
        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        ins.Add(Instruction.Create(OpCodes.Shr_Un));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Conv_U1));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Conv_U1));
        ins.Add(Instruction.Create(OpCodes.Call, writeByte));

        ins.Add(skipWrite);
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        ins.Add(Instruction.Create(OpCodes.Add));
        ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        ins.Add(loopCheck);
        ins.Add(Instruction.Create(OpCodes.Ldloc, decryptLimit));
        ins.Add(Instruction.Create(OpCodes.Blt, loopBody));

        // Authenticate decrypted RW bytes with SHA-256 against _h (masked with _k) BEFORE RW -> RX.
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        ins.Add(Instruction.Create(OpCodes.Stloc, tmpCode));
        ins.Add(Instruction.Create(OpCodes.Ldnull));
        ins.Add(Instruction.Create(OpCodes.Stloc, shaLocal));

        var hashTryStart = Instruction.Create(OpCodes.Ldloc, mem);
        var hashFinallyStart = Instruction.Create(OpCodes.Ldloc, shaLocal);
        var hashClearTmp = Instruction.Create(OpCodes.Ldloc, tmpCode);
        var hashEndFinally = Instruction.Create(OpCodes.Endfinally);
        var afterHashTry = Instruction.Create(OpCodes.Ldloc, actualHash);
        var integrityFail = Instruction.Create(OpCodes.Newobj, invalidOpDefaultCtor);

        ins.Add(hashTryStart);
        ins.Add(Instruction.Create(OpCodes.Ldloc, tmpCode));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Call, marshalCopy));
        ins.Add(Instruction.Create(OpCodes.Call, sha256Create));
        ins.Add(Instruction.Create(OpCodes.Stloc, shaLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, shaLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, tmpCode));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Callvirt, computeHash));
        ins.Add(Instruction.Create(OpCodes.Stloc, actualHash));
        ins.Add(Instruction.Create(OpCodes.Leave, afterHashTry));

        ins.Add(hashFinallyStart);
        ins.Add(Instruction.Create(OpCodes.Brfalse, hashClearTmp));
        ins.Add(Instruction.Create(OpCodes.Ldloc, shaLocal));
        ins.Add(Instruction.Create(OpCodes.Callvirt, dispose));
        ins.Add(hashClearTmp);
        ins.Add(Instruction.Create(OpCodes.Brfalse, hashEndFinally));
        ins.Add(Instruction.Create(OpCodes.Ldloc, tmpCode));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Ldloc, tmpCode));
        ins.Add(Instruction.Create(OpCodes.Ldlen));
        ins.Add(Instruction.Create(OpCodes.Conv_I4));
        ins.Add(Instruction.Create(OpCodes.Call, arrayClear));
        ins.Add(hashEndFinally);

        var hashLenOk = Instruction.Create(OpCodes.Ldsflda, hashBlobField);
        ins.Add(afterHashTry);
        ins.Add(Instruction.Create(OpCodes.Brfalse, integrityFail));
        ins.Add(Instruction.Create(OpCodes.Ldloc, actualHash));
        ins.Add(Instruction.Create(OpCodes.Ldlen));
        ins.Add(Instruction.Create(OpCodes.Conv_I4));
        ins.Add(Instruction.CreateLdcI4(KeySize));
        ins.Add(Instruction.Create(OpCodes.Beq, hashLenOk));
        ins.Add(Instruction.Create(OpCodes.Br, integrityFail));

        ins.Add(hashLenOk);
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Stloc, hashPtr));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Stloc, hashDiff));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));
        var hashCmpCheck = Instruction.Create(OpCodes.Ldloc, iLocal);
        var hashCmpBody = Instruction.Create(OpCodes.Ldloc, hashDiff);
        ins.Add(Instruction.Create(OpCodes.Br, hashCmpCheck));

        ins.Add(hashCmpBody);
        ins.Add(Instruction.Create(OpCodes.Ldloc, actualHash));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldelem_U1));
        ins.Add(Instruction.Create(OpCodes.Ldloc, keyLocal));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldelem_U1));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Ldloc, hashPtr));
        ins.Add(Instruction.Create(OpCodes.Ldloc, hashOff));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Add));
        ins.Add(Instruction.Create(OpCodes.Call, readByte));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Or));
        ins.Add(Instruction.Create(OpCodes.Stloc, hashDiff));
        ins.Add(Instruction.Create(OpCodes.Ldloc, iLocal));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        ins.Add(Instruction.Create(OpCodes.Add));
        ins.Add(Instruction.Create(OpCodes.Stloc, iLocal));

        ins.Add(hashCmpCheck);
        ins.Add(Instruction.CreateLdcI4(KeySize));
        ins.Add(Instruction.Create(OpCodes.Blt, hashCmpBody));

        ins.Add(Instruction.Create(OpCodes.Ldloc, actualHash));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.CreateLdcI4(KeySize));
        ins.Add(Instruction.Create(OpCodes.Call, arrayClear));

        var hashVerified = Instruction.Create(OpCodes.Nop);
        ins.Add(Instruction.Create(OpCodes.Ldloc, hashDiff));
        ins.Add(Instruction.Create(OpCodes.Brfalse, hashVerified));
        ins.Add(integrityFail);
        ins.Add(Instruction.Create(OpCodes.Throw));

        // Transition RW -> RX (strict W^X) and flush instruction cache.
        var protectOk = Instruction.Create(OpCodes.Ldc_I4_1);
        var protectFail = Instruction.Create(OpCodes.Call, msgProtectFailed);

        ins.Add(hashVerified);
        if (needKernel32 && needLibc)
        {
            var unixProtect = Instruction.Create(OpCodes.Ldloc, mem);
            ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
            ins.Add(Instruction.Create(OpCodes.Brfalse, unixProtect));
            EmitWinProtectAndFlush(ins, body, mem, codeLen, oldProt, virtualProtect!, getCurrentProcess!, flushInstructionCache!, protectOk, protectFail);

            ins.Add(unixProtect);
            EmitUnixProtectAndFlush(ins, mem, codeLen, isOsx, abiKind, mprotect!, sysIcacheInvalidate, protectOk, protectFail);
        }
        else if (needKernel32)
        {
            EmitWinProtectAndFlush(ins, body, mem, codeLen, oldProt, virtualProtect!, getCurrentProcess!, flushInstructionCache!, protectOk, protectFail);
        }
        else
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
            EmitUnixProtectAndFlush(ins, mem, codeLen, isOsx, abiKind, mprotect!, sysIcacheInvalidate, protectOk, protectFail);
        }

        ins.Add(protectFail);
        ins.Add(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
        ins.Add(Instruction.Create(OpCodes.Throw));

        // Mark committed and populate _fns.
        ins.Add(protectOk);
        ins.Add(Instruction.Create(OpCodes.Stloc, committed));
        InlineStringEmitter.EmitSplitInt32(body, fnCount);
        ins.Add(Instruction.Create(OpCodes.Newarr, intPtrType));
        ins.Add(Instruction.Create(OpCodes.Stloc, fnsLocal));

        for (var i = 0; i < fnCount; i++)
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, fnsLocal));
            ins.Add(Instruction.CreateLdcI4(i));
            ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
            if (targetAbi == NativeOffloadAbi.All)
            {
                var checkSysVOff = Instruction.Create(OpCodes.Ldloc, abiKind);
                var arm64Off = Instruction.Create(OpCodes.Nop);
                var storeEntry = Instruction.Create(OpCodes.Call, intPtrAdd);
                ins.Add(Instruction.Create(OpCodes.Ldloc, abiKind));
                ins.Add(Instruction.Create(OpCodes.Brtrue, checkSysVOff));
                InlineStringEmitter.EmitSplitInt32(body, win64Offsets[i]);
                ins.Add(Instruction.Create(OpCodes.Br, storeEntry));
                ins.Add(checkSysVOff);
                ins.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                ins.Add(Instruction.Create(OpCodes.Bne_Un, arm64Off));
                InlineStringEmitter.EmitSplitInt32(body, sysvOffsets[i]);
                ins.Add(Instruction.Create(OpCodes.Br, storeEntry));
                ins.Add(arm64Off);
                InlineStringEmitter.EmitSplitInt32(body, arm64Offsets[i]);
                ins.Add(storeEntry);
            }
            else
            {
                var off = emitWin64 ? win64Offsets[i] : emitSysV ? sysvOffsets[i] : arm64Offsets[i];
                InlineStringEmitter.EmitSplitInt32(body, off);
                ins.Add(Instruction.Create(OpCodes.Call, intPtrAdd));
            }
            ins.Add(Instruction.Create(OpCodes.Stelem_I));
        }

        ins.Add(Instruction.Create(OpCodes.Ldloc, fnsLocal));
        ins.Add(Instruction.Create(OpCodes.Stsfld, fnsField));

        var ret = Instruction.Create(OpCodes.Ret);
        ins.Add(Instruction.Create(OpCodes.Leave, ret));

        // Finally: scrub key buffer and release uncommitted native allocation on failure.
        var finallyStart = Instruction.Create(OpCodes.Ldsfld, keyField);
        var checkUncommitted = Instruction.Create(OpCodes.Ldloc, committed);
        var endFinally = Instruction.Create(OpCodes.Endfinally);

        ins.Add(finallyStart);
        ins.Add(Instruction.Create(OpCodes.Brfalse, checkUncommitted));
        ins.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        ins.Add(Instruction.Create(OpCodes.Ldlen));
        ins.Add(Instruction.Create(OpCodes.Conv_I4));
        ins.Add(Instruction.Create(OpCodes.Call, arrayClear));
        ins.Add(Instruction.Create(OpCodes.Ldnull));
        ins.Add(Instruction.Create(OpCodes.Stsfld, keyField));

        ins.Add(checkUncommitted);
        ins.Add(Instruction.Create(OpCodes.Brtrue, endFinally));
        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Beq, endFinally));
        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Beq, endFinally));

        if (needKernel32 && needLibc)
        {
            var unixFree = Instruction.Create(OpCodes.Ldloc, mem);
            ins.Add(Instruction.Create(OpCodes.Ldloc, isWindows));
            ins.Add(Instruction.Create(OpCodes.Brfalse, unixFree));
            ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            InlineStringEmitter.EmitSplitInt32(body, 0x8000); // MEM_RELEASE
            ins.Add(Instruction.Create(OpCodes.Call, virtualFree!));
            ins.Add(Instruction.Create(OpCodes.Pop));
            ins.Add(Instruction.Create(OpCodes.Br, endFinally));
            ins.Add(unixFree);
            ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Call, munmap!));
            ins.Add(Instruction.Create(OpCodes.Pop));
        }
        else if (needKernel32)
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            InlineStringEmitter.EmitSplitInt32(body, 0x8000); // MEM_RELEASE
            ins.Add(Instruction.Create(OpCodes.Call, virtualFree!));
            ins.Add(Instruction.Create(OpCodes.Pop));
        }
        else
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
            ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Call, munmap!));
            ins.Add(Instruction.Create(OpCodes.Pop));
        }

        ins.Add(endFinally);

        ins.Add(ret);

        // Inner hash-cleanup finally handler MUST precede outer finally handler in ECMA-335 EH tables.
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = hashTryStart,
            TryEnd = hashFinallyStart,
            HandlerStart = hashFinallyStart,
            HandlerEnd = afterHashTry
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = ret
        });

        body.SimplifyBranches();
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
        return method;
    }

    private static void EmitWinProtectAndFlush(
        IList<Instruction> ins,
        CilBody body,
        Local mem,
        Local codeLen,
        Local oldProt,
        MethodDef virtualProtect,
        MethodDef getCurrentProcess,
        MethodDef flushInstructionCache,
        Instruction protectOk,
        Instruction protectFail)
    {
        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Conv_U));
        InlineStringEmitter.EmitSplitInt32(body, 0x20); // PAGE_EXECUTE_READ
        ins.Add(Instruction.Create(OpCodes.Ldloca, oldProt));
        ins.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        ins.Add(Instruction.Create(OpCodes.Brfalse, protectFail));
        ins.Add(Instruction.Create(OpCodes.Call, getCurrentProcess));
        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Conv_U));
        ins.Add(Instruction.Create(OpCodes.Call, flushInstructionCache));
        ins.Add(Instruction.Create(OpCodes.Pop));
        ins.Add(Instruction.Create(OpCodes.Br, protectOk));
    }

    private static void EmitUnixProtectAndFlush(
        IList<Instruction> ins,
        Local mem,
        Local codeLen,
        Local isOsx,
        Local abiKind,
        MethodDef mprotect,
        MethodDef? sysIcacheInvalidate,
        Instruction protectOk,
        Instruction protectFail)
    {
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Conv_U));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_5)); // PROT_READ | PROT_EXEC
        ins.Add(Instruction.Create(OpCodes.Call, mprotect));
        ins.Add(Instruction.Create(OpCodes.Brtrue, protectFail));
        if (sysIcacheInvalidate is not null)
        {
            ins.Add(Instruction.Create(OpCodes.Ldloc, isOsx));
            ins.Add(Instruction.Create(OpCodes.Brfalse, protectOk));
            ins.Add(Instruction.Create(OpCodes.Ldloc, abiKind));
            ins.Add(Instruction.Create(OpCodes.Ldc_I4_2));
            ins.Add(Instruction.Create(OpCodes.Bne_Un, protectOk));
            ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
            ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
            ins.Add(Instruction.Create(OpCodes.Conv_U));
            ins.Add(Instruction.Create(OpCodes.Call, sysIcacheInvalidate));
        }
        ins.Add(Instruction.Create(OpCodes.Br, protectOk));
    }

    private static void EmitWin64Alloc(
        IList<Instruction> ins,
        CilBody body,
        Local codeLen,
        Local mem,
        MethodDef virtualAlloc,
        Instruction allocFail,
        Instruction checkKey)
    {
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Conv_U));
        InlineStringEmitter.EmitSplitInt32(body, 0x3000); // MEM_COMMIT | MEM_RESERVE
        InlineStringEmitter.EmitSplitInt32(body, 0x04);   // PAGE_READWRITE
        ins.Add(Instruction.Create(OpCodes.Call, virtualAlloc));
        ins.Add(Instruction.Create(OpCodes.Stloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Beq, allocFail));
        ins.Add(Instruction.Create(OpCodes.Br, checkKey));
    }

    private static void EmitUnixAlloc(
        IList<Instruction> ins,
        CilBody body,
        Local codeLen,
        Local mem,
        MethodDef mmap,
        Instruction allocFail,
        Instruction checkKey)
    {
        var linuxFlags = Instruction.Create(OpCodes.Nop);
        var doMmap = Instruction.Create(OpCodes.Nop);
        ins.Add(Instruction.Create(OpCodes.Brfalse, linuxFlags));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Conv_U));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_3)); // PROT_READ | PROT_WRITE
        InlineStringEmitter.EmitSplitInt32(body, 0x1002); // Darwin MAP_PRIVATE | MAP_ANON
        ins.Add(Instruction.Create(OpCodes.Br, doMmap));
        ins.Add(linuxFlags);
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Ldloc, codeLen));
        ins.Add(Instruction.Create(OpCodes.Conv_U));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_3)); // PROT_READ | PROT_WRITE
        InlineStringEmitter.EmitSplitInt32(body, 0x22); // Linux MAP_PRIVATE | MAP_ANONYMOUS
        ins.Add(doMmap);
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Call, mmap));
        ins.Add(Instruction.Create(OpCodes.Stloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Beq, allocFail));
        ins.Add(Instruction.Create(OpCodes.Ldloc, mem));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Bne_Un, checkKey));
        ins.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        ins.Add(Instruction.Create(OpCodes.Conv_I));
        ins.Add(Instruction.Create(OpCodes.Stloc, mem));
    }

    private static void EmitReadLeUInt32(IList<Instruction> ins, IMethod readByte, Local ptr, int offset)
    {
        ins.Add(Instruction.Create(OpCodes.Ldloc, ptr));
        ins.Add(Instruction.CreateLdcI4(offset));
        ins.Add(Instruction.Create(OpCodes.Call, readByte));

        ins.Add(Instruction.Create(OpCodes.Ldloc, ptr));
        ins.Add(Instruction.CreateLdcI4(offset + 1));
        ins.Add(Instruction.Create(OpCodes.Call, readByte));
        ins.Add(Instruction.CreateLdcI4(8));
        ins.Add(Instruction.Create(OpCodes.Shl));
        ins.Add(Instruction.Create(OpCodes.Or));

        ins.Add(Instruction.Create(OpCodes.Ldloc, ptr));
        ins.Add(Instruction.CreateLdcI4(offset + 2));
        ins.Add(Instruction.Create(OpCodes.Call, readByte));
        ins.Add(Instruction.CreateLdcI4(16));
        ins.Add(Instruction.Create(OpCodes.Shl));
        ins.Add(Instruction.Create(OpCodes.Or));

        ins.Add(Instruction.Create(OpCodes.Ldloc, ptr));
        ins.Add(Instruction.CreateLdcI4(offset + 3));
        ins.Add(Instruction.Create(OpCodes.Call, readByte));
        ins.Add(Instruction.CreateLdcI4(24));
        ins.Add(Instruction.Create(OpCodes.Shl));
        ins.Add(Instruction.Create(OpCodes.Or));
    }

    private static void EmitMurmurMix(IList<Instruction> ins, Local state)
    {
        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.CreateLdcI4(16));
        ins.Add(Instruction.Create(OpCodes.Shr_Un));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.CreateLdcI4(unchecked((int)0x85EBCA6Bu)));
        ins.Add(Instruction.Create(OpCodes.Mul));
        ins.Add(Instruction.Create(OpCodes.Stloc, state));

        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.CreateLdcI4(13));
        ins.Add(Instruction.Create(OpCodes.Shr_Un));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.CreateLdcI4(unchecked((int)0xC2B2AE35u)));
        ins.Add(Instruction.Create(OpCodes.Mul));
        ins.Add(Instruction.Create(OpCodes.Stloc, state));

        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.Create(OpCodes.Ldloc, state));
        ins.Add(Instruction.CreateLdcI4(16));
        ins.Add(Instruction.Create(OpCodes.Shr_Un));
        ins.Add(Instruction.Create(OpCodes.Xor));
        ins.Add(Instruction.Create(OpCodes.Stloc, state));
    }
}
