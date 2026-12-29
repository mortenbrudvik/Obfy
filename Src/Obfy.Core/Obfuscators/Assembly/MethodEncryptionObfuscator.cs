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
/// Stream-cipher encrypts method IL and the method metadata table in the PE image. A module
/// initializer unmasks the CSPRNG master key (optionally bound to <c>&lt;AntiTamper&gt;</c>),
/// decrypts the entry table and IL bodies before JIT using <c>VirtualProtect</c>, and scrubs
/// the metadata blob and key material from memory. Windows-only; generics and NativeAOT are
/// skipped or unsupported.
/// </summary>
public class MethodEncryptionObfuscator : IObfuscator
{
    private readonly ILogger<MethodEncryptionObfuscator> _logger;

    public MethodEncryptionObfuscator(ILogger<MethodEncryptionObfuscator> logger)
    {
        _logger = logger;
    }

    public string Name => "MethodEncryption";

    public int Priority => (int)ObfuscationPhase.MethodEncryption;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) =>
        settings.Protection.MethodEncryption && RuntimeProfileGating.AllowsPeMutation(settings.RuntimeProfile);

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var stats = new ObfuscationStatistics();

        try
        {
            var targets = new List<MethodDef>();
            var attributedOnly = context.Settings.Protection.MethodEncryptionTargetMode == ProtectionTargetMode.AttributedOnly;
            var genericSkipped = 0;
            var considered = 0;
            foreach (var type in module.GetTypes())
            {
                if (!RuntimeInjection.ShouldEncryptIl(context, type))
                    continue;
                if (type.IsGlobalModuleType)
                    continue;
                var isHelper = RuntimeInjection.IsInjectedHelper(context, type);
                if (!isHelper && !ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.MethodEncryption, context.Warnings))
                    continue;

                foreach (var method in type.Methods)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!isHelper && !ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.MethodEncryption, context.Warnings))
                        continue;
                    if (!isHelper && attributedOnly && !ObfuscationAttributeRules.HasExplicitInclude(method, ObfuscationFeature.MethodEncryption, context.Settings))
                        continue;
                    if (context.OffloadedNativeMethods.Contains(method))
                        continue;
                    if (!IsEncryptCandidate(method))
                        continue;

                    considered++;
                    if (method.HasGenericParameters || HasGenericDeclaringType(method.DeclaringType))
                    {
                        genericSkipped++;
                        context.SkippedItems.Add(SkippedItem.GenericMethodSkipped(method.FullName));
                        continue;
                    }

                    targets.Add(method);
                }
            }

            if (genericSkipped > 0 && considered > 0 && genericSkipped * 4 >= considered)
            {
                var warning =
                    $"Method encryption: skipped {genericSkipped} of {considered} candidate methods because they are generic " +
                    $"(not supported). Encrypted {targets.Count}.";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
            }

            if (targets.Count == 0)
            {
                const string unused =
                    "Method encryption was enabled but no eligible methods were encrypted.";
                context.Warnings.Add(unused);
                _logger.LogWarning("{Warning}", unused);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            var useJitHook = context.Settings.Protection.JitHookMethodEncryption;
            if (useJitHook &&
                (!context.Settings.Packing.Enabled ||
                 !context.Settings.Packing.IsNative ||
                 module.EntryPoint is null))
            {
                var fallbackWarning = module.EntryPoint is null
                    ? "JIT-hook method encryption requires an executable entry point; falling back to managed method encryption for library assemblies."
                    : "JIT-hook method encryption requires native packing (packing.enabled=true with a native RID: win-x64, win-arm64, linux-x64, or osx-arm64); falling back to managed method encryption.";
                context.Warnings.Add(fallbackWarning);
                _logger.LogWarning("{Warning}", fallbackWarning);
                useJitHook = false;
            }

            if (useJitHook)
            {
                const string jitHookWarning =
                    "JIT-hook method encryption requires a native packed host (ICorJitCompiler::compileMethod hook in Obfy.NativeHost for win-x64, win-arm64, linux-x64, or osx-arm64). Not NativeAOT / IL2CPP.";
                context.Warnings.Add(jitHookWarning);
                _logger.LogWarning("{Warning}", jitHookWarning);
            }
            else
            {
                const string windowsWarning =
                    "Method encryption is Windows-only (kernel32!VirtualProtect). Encrypted bodies stay ciphertext if decryption fails; invoking them will crash. Not NativeAOT / IL2CPP.";
                context.Warnings.Add(windowsWarning);
                _logger.LogWarning("{Warning}", windowsWarning);
            }

            var masterKey = RandomNumberGenerator.GetBytes(MethodEncryptionMetadata.MasterKeySize);
            try
            {
                // Group contiguously by declaring type when LazyMethodEncryption is enabled so each
                // type owns one contiguous slice [startIndex .. startIndex + count) in the v2 blob.
                var lazyMode = context.Settings.Protection.LazyMethodEncryption;
                if (useJitHook && lazyMode)
                {
                    const string supersedesWarning =
                        "JIT-hook method encryption supersedes lazyMethodEncryption; using on-demand native JIT decryption.";
                    context.Warnings.Add(supersedesWarning);
                    _logger.LogWarning("{Warning}", supersedesWarning);
                    lazyMode = false;
                }
                else if (lazyMode && module.EntryPoint is null)
                {
                    const string libraryFallbackWarning =
                        "Lazy method encryption requires an executable entry point; falling back to module-initializer decryption for library assemblies.";
                    context.Warnings.Add(libraryFallbackWarning);
                    _logger.LogWarning("{Warning}", libraryFallbackWarning);
                    lazyMode = false;
                }

                var orderedTargets = targets;
                List<LazyGroup>? lazyGroups = null;
                Dictionary<TypeDef, LazyGroup>? groupByType = null;
                if (lazyMode)
                {
                    (orderedTargets, lazyGroups, groupByType) = BuildLazyGroups(targets);
                }

                var buildParams = useJitHook ? null : MethodEncryptionBuildParams.Create();
                context.MethodEncryptionParams = buildParams;
                var tableNonceLo = buildParams?.TableNonceLo ?? MethodEncryptionMetadata.TableNonceLo;
                var tableNonceHi = buildParams?.TableNonceHi ?? MethodEncryptionMetadata.TableNonceHi;

                var distinctLegacyKeys = CreateDistinctKeys(orderedTargets.Count);
                var usedNonces = new HashSet<ulong>
                {
                    ((ulong)tableNonceHi << 32) | tableNonceLo
                };
                var entries = new EncryptedMethodBody[orderedTargets.Count];
                Span<byte> nonceBuf = stackalloc byte[8];
                for (var i = 0; i < orderedTargets.Count; i++)
                {
                    uint nonceLo;
                    uint nonceHi;
                    ulong packedNonce;
                    do
                    {
                        RandomNumberGenerator.Fill(nonceBuf);
                        nonceLo = BinaryPrimitives.ReadUInt32LittleEndian(nonceBuf[..4]);
                        nonceHi = BinaryPrimitives.ReadUInt32LittleEndian(nonceBuf[4..]);
                        packedNonce = ((ulong)nonceHi << 32) | nonceLo;
                    }
                    while ((nonceLo == 0 && nonceHi == 0) || !usedNonces.Add(packedNonce));

                    entries[i] = new EncryptedMethodBody(orderedTargets[i], nonceLo, nonceHi, distinctLegacyKeys[i]);
                }

                // Packed payloads run MethodImageDecryptor before LoadFromStream triggers <AntiTamper>.Verify(),
                // so only bind MethodEncryption to IntegrityBridgeSecret for unpacked runs when UnmaskKey exists.
                MethodDef? bridgeUnmaskMethod = null;
                byte[]? bridgeSecret = null;
                if (!context.Settings.Packing.Enabled &&
                    context.IntegrityBridgeSecret is { Length: 32 } secret &&
                    FindAntiTamperUnmaskMethod(module) is { } unmask)
                {
                    bridgeUnmaskMethod = unmask;
                    bridgeSecret = secret;
                }

                if (useJitHook)
                {
                    // Prevent RyuJIT from inlining raw ciphertext via ICorJitInfo::getMethodInfo;
                    // every encrypted body must compile through compileMethod so the native hook decrypts it.
                    foreach (var target in orderedTargets)
                        target.ImplAttributes = (target.ImplAttributes & ~MethodImplAttributes.AggressiveInlining) | MethodImplAttributes.NoInlining;

                    context.MethodEncryptionMetadata = new MethodEncryptionMetadata(entries, masterKey)
                    {
                        IsJitHook = true
                    };
                }
                else if (lazyMode)
                {
                    var decryptor = InjectLazyDecryptor(
                        module,
                        orderedTargets.Count,
                        lazyGroups!.Count,
                        masterKey,
                        buildParams!,
                        bridgeSecret,
                        bridgeUnmaskMethod,
                        out var decryptGroup);
                    RuntimeInjection.Register(context, decryptor);

                    foreach (var group in lazyGroups)
                    {
                        InjectLazyGroupInitializerCall(
                            context,
                            module,
                            group.Type,
                            decryptGroup,
                            group.StartIndex,
                            group.Count,
                            group.GroupId);
                    }

                    foreach (var target in orderedTargets)
                        target.ImplAttributes = (target.ImplAttributes & ~MethodImplAttributes.AggressiveInlining) | MethodImplAttributes.NoInlining;

                    var eagerlyDecryptedTypes = new HashSet<TypeDef>();
                    if (module.EntryPoint?.DeclaringType is { } epType &&
                        groupByType!.ContainsKey(epType))
                    {
                        eagerlyDecryptedTypes.Add(epType);
                    }

                    // ECMA-335 II.10.5.3.1 does not trigger a value type's .cctor on initobj / box /
                    // interface / virtual calls on default(T), so eagerly decrypt value-type groups.
                    foreach (var group in lazyGroups)
                    {
                        if (group.Type.IsValueType)
                            eagerlyDecryptedTypes.Add(group.Type);
                    }

                    // Reflection-dispatched ResolveMethod ldtoken targets in the VM interpreter (e.g.
                    // non-static-dispatch calls) lack direct IL call sites, so decrypt their groups eagerly.
                    CollectInterpreterEagerTypes(context, module, decryptor, groupByType!, eagerlyDecryptedTypes);

                    foreach (var group in lazyGroups)
                    {
                        if (eagerlyDecryptedTypes.Contains(group.Type) && !group.Type.IsGlobalModuleType)
                        {
                            InsertModuleInitializerLazyCall(
                                context,
                                module,
                                decryptGroup,
                                group.StartIndex,
                                group.Count,
                                group.GroupId);
                        }
                    }

                    InstrumentLazyCallSites(context, module, decryptor, decryptGroup, groupByType!, eagerlyDecryptedTypes);

                    var metadataGroups = lazyGroups
                        .Select(static g => new MethodEncryptionGroup(g.StartIndex, g.Count, g.GroupId))
                        .ToArray();
                    context.MethodEncryptionMetadata = new MethodEncryptionMetadata(entries, masterKey, metadataGroups, buildParams);
                }
                else
                {
                    var decryptor = InjectDecryptor(module, orderedTargets.Count, masterKey, buildParams!, bridgeSecret, bridgeUnmaskMethod);
                    RuntimeInjection.Register(context, decryptor);
                    var decrypt = decryptor.FindMethod("DecryptBodies")
                        ?? throw new InvalidOperationException("Method-encryption decryptor was not injected.");

                    RuntimeInjection.AppendHelperModuleInitializerCall(context, module, decrypt);

                    context.MethodEncryptionMetadata = new MethodEncryptionMetadata(entries, masterKey, groups: null, buildParams);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }

            stats.ProtectionsApplied = targets.Count;
            stats.MethodsEncrypted = targets.Count;
            _logger.LogInformation("Prepared {Count} methods for IL encryption", targets.Count);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Method encryption injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Method encryption failed: {ex.Message}", ex));
        }
    }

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

    private static bool HasGenericDeclaringType(TypeDef? declaringType)
    {
        for (var current = declaringType; current is not null; current = current.DeclaringType)
        {
            if (current.HasGenericParameters)
                return true;
        }

        return false;
    }

    private static bool IsEncryptCandidate(MethodDef method)
    {
        if (!method.HasBody || method.Body.Instructions.Count < 2)
            return false;
        if (method.IsAbstract || method.IsPinvokeImpl || method.IsNative || method.IsUnmanaged)
            return false;
        if (method.IsStaticConstructor)
            return false;
        return true;
    }

    /// <summary>
    /// Assigns each method a non-zero single-byte XOR key. A byte has only 255 non-zero values, so keys
    /// are pairwise distinct for at most 255 methods; beyond that they must repeat. Keys are dealt from a
    /// fresh random permutation of 1..255 per block of 255 methods: distinct inside every block, and once
    /// methods outnumber keys the reuse is spread evenly instead of piling onto a few keys.
    /// </summary>
    internal static byte[] CreateDistinctKeys(int count)
    {
        const int nonZeroKeys = 255;
        var keys = new byte[count];
        var block = new byte[nonZeroKeys];
        for (var i = 0; i < count; i++)
        {
            var slot = i % nonZeroKeys;
            if (slot == 0)
            {
                for (var k = 0; k < nonZeroKeys; k++)
                    block[k] = (byte)(k + 1);
                Random.Shared.Shuffle(block);
            }

            keys[i] = block[slot];
        }

        return keys;
    }

    private readonly record struct LazyGroup(TypeDef Type, int StartIndex, int Count, int GroupId);

    private static (
        List<MethodDef> OrderedTargets,
        List<LazyGroup> Groups,
        Dictionary<TypeDef, LazyGroup> GroupByType) BuildLazyGroups(List<MethodDef> targets)
    {
        var byType = new Dictionary<TypeDef, List<MethodDef>>();
        var typeOrder = new List<TypeDef>();
        foreach (var target in targets)
        {
            if (!byType.TryGetValue(target.DeclaringType, out var list))
            {
                list = new List<MethodDef>();
                byType[target.DeclaringType] = list;
                typeOrder.Add(target.DeclaringType);
            }

            list.Add(target);
        }

        var ordered = new List<MethodDef>(targets.Count);
        var groups = new List<LazyGroup>(typeOrder.Count);
        var groupByType = new Dictionary<TypeDef, LazyGroup>(typeOrder.Count);
        for (var g = 0; g < typeOrder.Count; g++)
        {
            var declType = typeOrder[g];
            var methods = byType[declType];
            var group = new LazyGroup(declType, ordered.Count, methods.Count, g);
            groups.Add(group);
            groupByType[declType] = group;
            ordered.AddRange(methods);
        }

        return (ordered, groups, groupByType);
    }

    private static void InjectLazyGroupInitializerCall(
        PipelineContext context,
        ModuleDef module,
        TypeDef declaringType,
        MethodDef decryptGroup,
        int startIndex,
        int count,
        int groupId)
    {
        if (declaringType.IsGlobalModuleType)
        {
            InsertModuleInitializerLazyCall(context, module, decryptGroup, startIndex, count, groupId);
            return;
        }

        // Clearing BeforeFieldInit guarantees the CLR enforces strict type-initializer semantics
        // before static members or constructors execute (ECMA-335 II.10.5.3.3).
        declaringType.Attributes &= ~TypeAttributes.BeforeFieldInit;
        var cctor = FindOrCreateTypeStaticConstructor(module, declaringType);
        var body = cctor.Body!;
        body.Instructions.Insert(0, Instruction.CreateLdcI4(startIndex));
        body.Instructions.Insert(1, Instruction.CreateLdcI4(count));
        body.Instructions.Insert(2, Instruction.CreateLdcI4(groupId));
        body.Instructions.Insert(3, Instruction.Create(OpCodes.Call, decryptGroup));
        RuntimeInjection.EnsureModuleInitializerMaxStack(body);
        body.SimplifyBranches();
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    private static void InsertModuleInitializerLazyCall(
        PipelineContext context,
        ModuleDef module,
        MethodDef decryptGroup,
        int startIndex,
        int count,
        int groupId)
    {
        var initializer = ObfuscatorHelpers.FindOrCreateModuleInitializer(module, requireBody: true);
        var body = initializer.Body!;
        var instructions = body.Instructions;
        var insertIndex = 0;
        while (insertIndex < instructions.Count)
        {
            if (instructions[insertIndex].OpCode.Code == Code.Call &&
                instructions[insertIndex].Operand is IMethod called &&
                called.DeclaringType is TypeDef declaringType &&
                RuntimeInjection.IsInjectedHelper(context, declaringType))
            {
                insertIndex++;
                continue;
            }

            if (insertIndex + 3 < instructions.Count &&
                instructions[insertIndex].IsLdcI4() &&
                instructions[insertIndex + 1].IsLdcI4() &&
                instructions[insertIndex + 2].IsLdcI4() &&
                instructions[insertIndex + 3].OpCode.Code == Code.Call &&
                instructions[insertIndex + 3].Operand is IMethod calledGroup &&
                calledGroup.DeclaringType is TypeDef groupDeclaringType &&
                RuntimeInjection.IsInjectedHelper(context, groupDeclaringType))
            {
                insertIndex += 4;
                continue;
            }

            break;
        }

        instructions.Insert(insertIndex, Instruction.CreateLdcI4(startIndex));
        instructions.Insert(insertIndex + 1, Instruction.CreateLdcI4(count));
        instructions.Insert(insertIndex + 2, Instruction.CreateLdcI4(groupId));
        instructions.Insert(insertIndex + 3, Instruction.Create(OpCodes.Call, decryptGroup));
        RuntimeInjection.EnsureModuleInitializerMaxStack(body);
        body.SimplifyBranches();
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    private static MethodDef FindOrCreateTypeStaticConstructor(ModuleDef module, TypeDef declaringType)
    {
        var cctor = declaringType.Methods.FirstOrDefault(m => m.IsStaticConstructor || m.Name == ".cctor");
        if (cctor is not null)
        {
            if (cctor.Body is null)
            {
                throw new InvalidOperationException(
                    $"Cannot inject lazy method decryption: '{declaringType.FullName}..cctor' has no IL body.");
            }

            return cctor;
        }

        cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        cctor.Body = body;
        declaringType.Methods.Add(cctor);
        return cctor;
    }

    private static void CollectInterpreterEagerTypes(
        PipelineContext context,
        ModuleDef module,
        TypeDef decryptorType,
        Dictionary<TypeDef, LazyGroup> groupByType,
        HashSet<TypeDef> eagerlyDecryptedTypes)
    {
        foreach (var type in module.GetTypes())
        {
            if (type == decryptorType || !RuntimeInjection.IsInterpreter(context, type))
                continue;

            var directTargets = new HashSet<MethodDef>();
            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0)
                    continue;

                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn or Code.Ldvirtftn))
                        continue;
                    if (instr.Operand is not IMethod called)
                        continue;

                    var targetMethod = ResolveModuleMethod(module, called);
                    if (targetMethod is not null && !targetMethod.IsStaticConstructor)
                        directTargets.Add(targetMethod);
                }
            }

            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0)
                    continue;

                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.OpCode.Code != Code.Ldtoken || instr.Operand is not IMethod ldtokenMethod)
                        continue;

                    var targetMethod = ResolveModuleMethod(module, ldtokenMethod);
                    if (targetMethod is null || targetMethod.IsStaticConstructor || directTargets.Contains(targetMethod))
                        continue;

                    if (targetMethod.DeclaringType is { } targetType && groupByType.ContainsKey(targetType))
                        eagerlyDecryptedTypes.Add(targetType);
                }
            }
        }
    }

    private static void InstrumentLazyCallSites(
        PipelineContext context,
        ModuleDef module,
        TypeDef decryptorType,
        MethodDef decryptGroup,
        Dictionary<TypeDef, LazyGroup> groupByType,
        HashSet<TypeDef> eagerlyDecryptedTypes)
    {
        foreach (var type in module.GetTypes())
        {
            if (type == decryptorType)
                continue;
            if (RuntimeInjection.IsInjectedHelper(context, type) &&
                !RuntimeInjection.ShouldEncryptIl(context, type) &&
                !RuntimeInjection.IsInterpreter(context, type))
            {
                continue;
            }

            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0)
                    continue;

                InstrumentMethodLazyCallSites(module, method, type, decryptGroup, groupByType, eagerlyDecryptedTypes);
            }
        }
    }

    private static void InstrumentMethodLazyCallSites(
        ModuleDef module,
        MethodDef method,
        TypeDef callerType,
        MethodDef decryptGroup,
        Dictionary<TypeDef, LazyGroup> groupByType,
        HashSet<TypeDef> eagerlyDecryptedTypes)
    {
        var body = method.Body!;
        var instructions = body.Instructions;
        var modified = false;
        var pendingGroups = new List<LazyGroup>(2);

        for (var i = instructions.Count - 1; i >= 0; i--)
        {
            var instr = instructions[i];
            if (instr.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn or Code.Ldvirtftn))
                continue;
            if (instr.Operand is not IMethod called || ReferenceEquals(called, decryptGroup))
                continue;

            var prefixStart = i;
            while (prefixStart > 0 && ObfuscatorHelpers.IsPrefix(instructions[prefixStart - 1]))
                prefixStart--;

            pendingGroups.Clear();

            var targetMethod = ResolveModuleMethod(module, called);
            if (targetMethod is not null && !targetMethod.IsStaticConstructor)
                TryAddTargetGroup(targetMethod.DeclaringType, callerType, groupByType, eagerlyDecryptedTypes, pendingGroups);

            for (var p = prefixStart; p < i; p++)
            {
                if (instructions[p].OpCode.Code == Code.Constrained &&
                    instructions[p].Operand is ITypeDefOrRef constrainedRef)
                {
                    var constrainedType = UnwrapTypeDef(constrainedRef);
                    if (constrainedType is not null && constrainedType.Module == module)
                        TryAddTargetGroup(constrainedType, callerType, groupByType, eagerlyDecryptedTypes, pendingGroups);
                }
            }

            if (pendingGroups.Count == 0)
                continue;

            var origFirst = instructions[prefixStart];
            var clonedFirst = new Instruction(origFirst.OpCode, origFirst.Operand)
            {
                SequencePoint = origFirst.SequencePoint
            };
            origFirst.SequencePoint = null;
            ObfuscatorHelpers.SetLdcI4(origFirst, pendingGroups[0].StartIndex);

            var insertAt = prefixStart + 1;
            instructions.Insert(insertAt++, Instruction.CreateLdcI4(pendingGroups[0].Count));
            instructions.Insert(insertAt++, Instruction.CreateLdcI4(pendingGroups[0].GroupId));
            instructions.Insert(insertAt++, Instruction.Create(OpCodes.Call, decryptGroup));

            for (var g = 1; g < pendingGroups.Count; g++)
            {
                instructions.Insert(insertAt++, Instruction.CreateLdcI4(pendingGroups[g].StartIndex));
                instructions.Insert(insertAt++, Instruction.CreateLdcI4(pendingGroups[g].Count));
                instructions.Insert(insertAt++, Instruction.CreateLdcI4(pendingGroups[g].GroupId));
                instructions.Insert(insertAt++, Instruction.Create(OpCodes.Call, decryptGroup));
            }

            instructions.Insert(insertAt, clonedFirst);

            i = prefixStart;
            modified = true;
        }

        if (modified)
        {
            if (body.KeepOldMaxStack)
                body.MaxStack = (ushort)Math.Min(ushort.MaxValue, Math.Max(body.MaxStack + 4, 8));
            body.SimplifyBranches();
            body.OptimizeBranches();
            body.UpdateInstructionOffsets();
        }
    }

    private static MethodDef? ResolveModuleMethod(ModuleDef module, IMethod called)
    {
        while (called is MethodSpec ms)
            called = ms.Method;

        if (called is MethodDef md)
            return md.Module == module ? md : null;

        if (called is MemberRef)
        {
            var resolved = called.ResolveMethodDef();
            if (resolved is not null && resolved.Module == module)
                return resolved;
        }

        return null;
    }

    private static TypeDef? UnwrapTypeDef(ITypeDefOrRef type)
    {
        if (type is TypeSpec spec)
        {
            var sig = spec.TypeSig?.RemovePinnedAndModifiers();
            if (sig is GenericInstSig gi)
                return gi.GenericType?.TypeDefOrRef?.ResolveTypeDef();
            return sig?.ToTypeDefOrRef()?.ResolveTypeDef();
        }

        return type.ResolveTypeDef();
    }

    private static void TryAddTargetGroup(
        TypeDef? targetType,
        TypeDef callerType,
        Dictionary<TypeDef, LazyGroup> groupByType,
        HashSet<TypeDef> eagerlyDecryptedTypes,
        List<LazyGroup> pendingGroups)
    {
        if (targetType is null || targetType == callerType || eagerlyDecryptedTypes.Contains(targetType))
            return;
        if (!groupByType.TryGetValue(targetType, out var group))
            return;

        for (var i = 0; i < pendingGroups.Count; i++)
        {
            if (pendingGroups[i].GroupId == group.GroupId)
                return;
        }

        pendingGroups.Add(group);
    }

    private static TypeDef CreateDecryptorTypeBase(
        ModuleDef module,
        int methodCount,
        byte[] masterKey,
        MethodEncryptionBuildParams buildParams,
        byte[]? bridgeSecret,
        out FieldDef blobField,
        out MethodDef virtualProtect,
        out MethodDef keyByte,
        out MethodDef readUInt32)
    {
        var typeDef = new TypeDefUser(
            "Obfy.Runtime",
            "<MethodCrypt>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };

        var blobType = new TypeDefUser("Obfy.Runtime", "<MethodCryptBlob>",
            FrameworkReferences.Type(module, "System", "ValueType"))
        {
            Attributes = TypeAttributes.NestedPrivate | TypeAttributes.ExplicitLayout |
                         TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit
        };
        var blobSize = MethodEncryptionMetadata.V2BlobSize(methodCount);
        blobType.ClassLayout = new ClassLayoutUser(1, (uint)blobSize);
        typeDef.NestedTypes.Add(blobType);

        var blob = new byte[blobSize];
        buildParams.Magic.CopyTo(blob.AsSpan(0, MethodEncryptionMetadata.MagicLength));
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(MethodEncryptionMetadata.FormatVersionOffset), MethodEncryptionMetadata.FormatVersion);
        var keyMask = buildParams.KeyMask;
        for (var k = 0; k < MethodEncryptionMetadata.MasterKeySize; k++)
        {
            var masked = (byte)(masterKey[k] ^ keyMask[k]);
            if (bridgeSecret is not null)
                masked ^= bridgeSecret[k];
            blob[MethodEncryptionMetadata.MasterKeyOffset + k] = masked;
        }

        blobField = new FieldDefUser(
            "_blob",
            new FieldSig(blobType.ToTypeSig()),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.HasFieldRVA)
        {
            InitialValue = blob
        };
        typeDef.Fields.Add(blobField);

        virtualProtect = CreateVirtualProtect(module);
        keyByte = CreateKeyByteMethod(module);
        readUInt32 = CreateReadUInt32Method(module);
        typeDef.Methods.Add(virtualProtect);
        typeDef.Methods.Add(keyByte);
        typeDef.Methods.Add(readUInt32);
        return typeDef;
    }

    private static TypeDef InjectDecryptor(
        ModuleDef module,
        int methodCount,
        byte[] masterKey,
        MethodEncryptionBuildParams buildParams,
        byte[]? bridgeSecret,
        MethodDef? bridgeUnmaskMethod)
    {
        var typeDef = CreateDecryptorTypeBase(
            module, methodCount, masterKey, buildParams, bridgeSecret,
            out var blobField, out var virtualProtect, out var keyByte, out var readUInt32);
        typeDef.Methods.Add(CreateDecryptBodies(
            module, typeDef, blobField, virtualProtect, keyByte, readUInt32, buildParams, bridgeUnmaskMethod));
        module.Types.Add(typeDef);
        return typeDef;
    }

    private static TypeDef InjectLazyDecryptor(
        ModuleDef module,
        int methodCount,
        int groupCount,
        byte[] masterKey,
        MethodEncryptionBuildParams buildParams,
        byte[]? bridgeSecret,
        MethodDef? bridgeUnmaskMethod,
        out MethodDef decryptGroup)
    {
        var typeDef = CreateDecryptorTypeBase(
            module, methodCount, masterKey, buildParams, bridgeSecret,
            out var blobField, out var virtualProtect, out var keyByte, out var readUInt32);

        var lockField = new FieldDefUser(
            "_lock",
            new FieldSig(module.CorLibTypes.Object),
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly);
        var doneField = new FieldDefUser(
            "_done",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        var keyField = new FieldDefUser(
            "_key",
            new FieldSig(new SZArraySig(module.CorLibTypes.Byte)),
            FieldAttributes.Private | FieldAttributes.Static);
        var remainingGroupsField = new FieldDefUser(
            "_remainingGroups",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);

        typeDef.Fields.Add(lockField);
        typeDef.Fields.Add(doneField);
        typeDef.Fields.Add(keyField);
        typeDef.Fields.Add(remainingGroupsField);

        var cctor = CreateLazyDecryptorCctor(module, groupCount, lockField, doneField, remainingGroupsField);
        typeDef.Methods.Add(cctor);

        decryptGroup = CreateDecryptGroup(
            module, typeDef, blobField, lockField, doneField, keyField, remainingGroupsField,
            virtualProtect, keyByte, readUInt32, buildParams, bridgeUnmaskMethod);
        typeDef.Methods.Add(decryptGroup);

        module.Types.Add(typeDef);
        return typeDef;
    }

    private static MethodDef CreateLazyDecryptorCctor(
        ModuleDef module,
        int groupCount,
        FieldDef lockField,
        FieldDef doneField,
        FieldDef remainingGroupsField)
    {
        var objectCtor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            module.CorLibTypes.Object.TypeDefOrRef);

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);

        var body = new CilBody { InitLocals = true };
        cctor.Body = body;

        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, objectCtor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, lockField));
        body.Instructions.Add(Instruction.CreateLdcI4(groupCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, doneField));
        body.Instructions.Add(Instruction.CreateLdcI4(groupCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, remainingGroupsField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return cctor;
    }

    private static MethodDef CreateVirtualProtect(ModuleDef module)
    {
        var uint32 = module.CorLibTypes.UInt32;
        return new MethodDefUser(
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
    }

    private static MethodDef CreateKeyByteMethod(ModuleDef module)
    {
        var method = new MethodDefUser(
            "KeyByte",
            MethodSig.CreateStatic(
                module.CorLibTypes.Byte,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32,
                module.CorLibTypes.UInt32,
                module.CorLibTypes.UInt32),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var sLocal = new Local(module.CorLibTypes.UInt32);
        body.Variables.Add(sLocal);

        // uint s = nLo ^ unchecked((uint)(j * 0x9E3779B9u)) ^ unchecked(nHi * 0x85EBCA6Bu);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x9E3779B9u)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_3));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x85EBCA6Bu)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // s ^= s >> 16;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // s = unchecked(s * 0x7FEB352Du);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)0x7FEB352Du)));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // s ^= s >> 15;
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(15));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, sLocal));

        // return (byte)(key[(j + (int)(nLo & 31u)) & 31] ^ (s & 0xFFu) ^ ((s >> 8) & 0xFFu));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.CreateLdcI4(31));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.CreateLdcI4(31));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.CreateLdcI4(0xFF));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, sLocal));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Shr_Un));
        body.Instructions.Add(Instruction.CreateLdcI4(0xFF));
        body.Instructions.Add(Instruction.Create(OpCodes.And));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateReadUInt32Method(ModuleDef module)
    {
        var method = new MethodDefUser(
            "ReadUInt32",
            MethodSig.CreateStatic(
                module.CorLibTypes.UInt32,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.Int32),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_3));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.CreateLdcI4(24));
        body.Instructions.Add(Instruction.Create(OpCodes.Shl));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        return method;
    }

    private sealed class MethodEncryptionRefs
    {
        public ITypeDefOrRef DllNotFound { get; }
        public ITypeDefOrRef EntryNotFound { get; }
        public MemberRefUser GetTypeFromHandle { get; }
        public MemberRefUser GetModule { get; }
        public MemberRefUser GetHinstance { get; }
        public MemberRefUser IntPtrAdd { get; }
        public MemberRefUser ReadInt32 { get; }
        public MemberRefUser ReadByte { get; }
        public MemberRefUser WriteByte { get; }
        public MemberRefUser ArrayClear { get; }
        public MemberRefUser FailFast { get; }
        public MemberRefUser PnsCtor { get; }
        public MemberRefUser MonitorEnter { get; }
        public MemberRefUser MonitorExit { get; }

        public MethodEncryptionRefs(ModuleDef module)
        {
            var marshalType = FrameworkReferences.Type(module, "System.Runtime.InteropServices", "Marshal");
            var moduleType = FrameworkReferences.Type(module, "System.Reflection", "Module");
            var typeType = FrameworkReferences.Type(module, "System", "Type");
            var runtimeTypeHandle = FrameworkReferences.Type(module, "System", "RuntimeTypeHandle");
            var intPtrType = FrameworkReferences.Type(module, "System", "IntPtr");
            var arrayType = FrameworkReferences.Type(module, "System", "Array");
            var env = FrameworkReferences.Type(module, "System", "Environment");
            var platformNotSupported = FrameworkReferences.Type(module, "System", "PlatformNotSupportedException");
            var monitorType = FrameworkReferences.Type(module, "System.Threading", "Monitor");

            DllNotFound = FrameworkReferences.Type(module, "System", "DllNotFoundException");
            EntryNotFound = FrameworkReferences.Type(module, "System", "EntryPointNotFoundException");

            GetTypeFromHandle = new MemberRefUser(module, "GetTypeFromHandle",
                MethodSig.CreateStatic(new ClassSig(typeType), new ValueTypeSig(runtimeTypeHandle)), typeType);
            GetModule = new MemberRefUser(module, "get_Module",
                MethodSig.CreateInstance(new ClassSig(moduleType)), typeType);
            GetHinstance = new MemberRefUser(module, "GetHINSTANCE",
                MethodSig.CreateStatic(module.CorLibTypes.IntPtr, new ClassSig(moduleType)), marshalType);
            IntPtrAdd = new MemberRefUser(module, "Add",
                MethodSig.CreateStatic(module.CorLibTypes.IntPtr, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), intPtrType);
            ReadInt32 = new MemberRefUser(module, "ReadInt32",
                MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), marshalType);
            ReadByte = new MemberRefUser(module, "ReadByte",
                MethodSig.CreateStatic(module.CorLibTypes.Byte, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32), marshalType);
            WriteByte = new MemberRefUser(module, "WriteByte",
                MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.IntPtr, module.CorLibTypes.Int32, module.CorLibTypes.Byte), marshalType);
            ArrayClear = new MemberRefUser(module, "Clear",
                MethodSig.CreateStatic(module.CorLibTypes.Void, new ClassSig(arrayType), module.CorLibTypes.Int32, module.CorLibTypes.Int32), arrayType);
            FailFast = new MemberRefUser(module, "FailFast",
                MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.String), env);
            PnsCtor = new MemberRefUser(module, ".ctor",
                MethodSig.CreateInstance(module.CorLibTypes.Void), platformNotSupported);
            MonitorEnter = new MemberRefUser(module, "Enter",
                MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Object, new ByRefSig(module.CorLibTypes.Boolean)), monitorType);
            MonitorExit = new MemberRefUser(module, "Exit",
                MethodSig.CreateStatic(module.CorLibTypes.Void, module.CorLibTypes.Object), monitorType);
        }
    }

    private static void EmitUnmaskMasterKey(
        ModuleDef module,
        CilBody body,
        MethodEncryptionRefs refs,
        Local blob,
        Local keyBuf,
        Local maskBuf,
        Local k,
        MethodEncryptionBuildParams buildParams,
        MethodDef? bridgeUnmaskMethod)
    {
        DecryptorIl.EmitEncodedKeyToLocal(body, module, maskBuf, buildParams.KeyMask);

        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        var keyCheck = Instruction.Create(OpCodes.Ldloc, k);
        var keyBody = Instruction.Create(OpCodes.Ldloc, keyBuf);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, keyCheck));

        body.Instructions.Add(keyBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeyOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ReadByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, maskBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        body.Instructions.Add(keyCheck);
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, keyBody));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, maskBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, maskBuf));

        if (bridgeUnmaskMethod is not null)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, bridgeUnmaskMethod));
        }
    }

    private static void EmitDecryptEntryTable(
        ModuleDef module,
        CilBody body,
        MethodEncryptionRefs refs,
        Local blob,
        Local keyBuf,
        Local tableLen,
        Local table,
        Local k,
        MethodDef keyByteMethod,
        MethodEncryptionBuildParams buildParams,
        Local? tableStartByte)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Newarr, module.CorLibTypes.Byte.TypeDefOrRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, table));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        var tblCheck = Instruction.Create(OpCodes.Ldloc, k);
        var tblBody = Instruction.Create(OpCodes.Ldloc, table);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, tblCheck));

        body.Instructions.Add(tblBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        if (tableStartByte is not null)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableStartByte));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
        }
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2HeaderSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ReadByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        if (tableStartByte is not null)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableStartByte));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
        }
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)buildParams.TableNonceLo)));
        body.Instructions.Add(Instruction.CreateLdcI4(unchecked((int)buildParams.TableNonceHi)));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, keyByteMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stelem_I1));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        body.Instructions.Add(tblCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, tblBody));
    }

    private static void EmitDecryptMethodBodiesLoop(
        CilBody body,
        MethodEncryptionRefs refs,
        MethodDef virtualProtect,
        MethodDef keyByteMethod,
        MethodDef readUInt32Method,
        Local addr,
        Local keyBuf,
        Local table,
        Func<Instruction> loadCount,
        Local i,
        Local entryOff,
        Local rva,
        Local header,
        Local size,
        Local nonceLo,
        Local nonceHi,
        Local j,
        Local byteOff,
        Local plainByte,
        Local oldProtect,
        Local restoredProtect)
    {
        var loopCheck = Instruction.Create(OpCodes.Ldloc, i);
        var innerCheck = Instruction.Create(OpCodes.Ldloc, j);
        var next = Instruction.Create(OpCodes.Ldloc, i);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, i));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, loopCheck));

        var loopBody = Instruction.Create(OpCodes.Ldloc, i);
        body.Instructions.Add(loopBody);
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2EntrySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, entryOff));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, rva));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_4));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, header));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_8));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, size));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.CreateLdcI4(12));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nonceLo));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, entryOff));
        body.Instructions.Add(Instruction.CreateLdcI4(16));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, readUInt32Method));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, nonceHi));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rva));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.CreateLdcI4(60));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.CreateLdcI4(0x10000000));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceLo));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceHi));
        body.Instructions.Add(Instruction.Create(OpCodes.Or));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, next));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rva));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.IntPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        InlineStringEmitter.EmitSplitInt32(body, 0x04);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        var xorStart = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, xorStart));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.FailFast));

        body.Instructions.Add(xorStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, innerCheck));

        var innerBody = Instruction.Create(OpCodes.Ldloc, rva);
        body.Instructions.Add(innerBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, byteOff));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, byteOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ReadByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceLo));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, nonceHi));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, keyByteMethod));
        body.Instructions.Add(Instruction.Create(OpCodes.Xor));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, plainByte));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, byteOff));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, plainByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.WriteByte));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, j));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, j));

        body.Instructions.Add(innerCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, innerBody));

        // Restore original page protection so .text pages do not remain RWX.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, rva));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.IntPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, header));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, size));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, restoredProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, next));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.FailFast));

        body.Instructions.Add(next);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, i));

        body.Instructions.Add(loopCheck);
        body.Instructions.Add(loadCount());
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, loopBody));
    }

    private static void EmitVirtualProtectScrubRange(
        CilBody body,
        MethodEncryptionRefs refs,
        MethodDef virtualProtect,
        Local scrubPtr,
        Local scrubLen,
        Local k,
        Local oldProtect,
        Local restoredProtect)
    {
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubPtr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        InlineStringEmitter.EmitSplitInt32(body, 0x04);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        var scrubLoopStart = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, scrubLoopStart));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.FailFast));

        body.Instructions.Add(scrubLoopStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        var scrubCheck = Instruction.Create(OpCodes.Ldloc, k);
        var scrubBody = Instruction.Create(OpCodes.Ldloc, scrubPtr);
        body.Instructions.Add(Instruction.Create(OpCodes.Br, scrubCheck));

        body.Instructions.Add(scrubBody);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.WriteByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        body.Instructions.Add(scrubCheck);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, scrubBody));

        var afterRestore = Instruction.Create(OpCodes.Nop);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubPtr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, scrubLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, oldProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, restoredProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, virtualProtect));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, afterRestore));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.FailFast));
        body.Instructions.Add(afterRestore);
    }

    private static MethodDef CreateDecryptGroup(
        ModuleDef module,
        TypeDef declaringType,
        FieldDef blobField,
        FieldDef lockField,
        FieldDef doneField,
        FieldDef keyField,
        FieldDef remainingGroupsField,
        MethodDef virtualProtect,
        MethodDef keyByteMethod,
        MethodDef readUInt32Method,
        MethodEncryptionBuildParams buildParams,
        MethodDef? bridgeUnmaskMethod)
    {
        var method = new MethodDefUser(
            "DecryptGroup",
            MethodSig.CreateStatic(
                module.CorLibTypes.Void,
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32,
                module.CorLibTypes.Int32),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var refs = new MethodEncryptionRefs(module);
        var byteTypeRef = module.CorLibTypes.Byte.TypeDefOrRef;

        var lockTaken = new Local(module.CorLibTypes.Boolean);
        var addr = new Local(module.CorLibTypes.IntPtr);
        var blob = new Local(module.CorLibTypes.IntPtr);
        var blobCount = new Local(module.CorLibTypes.Int32);
        var formatVersion = new Local(module.CorLibTypes.Int32);
        var keyBuf = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var maskBuf = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var k = new Local(module.CorLibTypes.Int32);
        var tableStartByte = new Local(module.CorLibTypes.Int32);
        var tableLen = new Local(module.CorLibTypes.Int32);
        var table = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var i = new Local(module.CorLibTypes.Int32);
        var entryOff = new Local(module.CorLibTypes.Int32);
        var rva = new Local(module.CorLibTypes.Int32);
        var header = new Local(module.CorLibTypes.Int32);
        var size = new Local(module.CorLibTypes.Int32);
        var nonceLo = new Local(module.CorLibTypes.UInt32);
        var nonceHi = new Local(module.CorLibTypes.UInt32);
        var j = new Local(module.CorLibTypes.Int32);
        var byteOff = new Local(module.CorLibTypes.Int32);
        var plainByte = new Local(module.CorLibTypes.Int32);
        var oldProtect = new Local(module.CorLibTypes.UInt32);
        var restoredProtect = new Local(module.CorLibTypes.UInt32);
        var scrubPtr = new Local(module.CorLibTypes.IntPtr);
        var scrubLen = new Local(module.CorLibTypes.Int32);

        foreach (var local in new[]
                 {
                     lockTaken, addr, blob, blobCount, formatVersion, keyBuf, maskBuf, k, tableStartByte, tableLen,
                     table, i, entryOff, rva, header, size, nonceLo, nonceHi, j, byteOff, plainByte,
                     oldProtect, restoredProtect, scrubPtr, scrubLen
                 })
        {
            body.Variables.Add(local);
        }

        var ret = Instruction.Create(OpCodes.Ret);
        var outerTryStart = Instruction.Create(OpCodes.Ldc_I4_0);
        var markDoneAndLeave = Instruction.Create(OpCodes.Ldsfld, remainingGroupsField);
        var leaveInner = Instruction.Create(OpCodes.Nop);
        var finallyStart = Instruction.Create(OpCodes.Ldloc, table);
        var finallyCheckKey = Instruction.Create(OpCodes.Ldloc, keyBuf);
        var finallyCheckLock = Instruction.Create(OpCodes.Ldloc, lockTaken);
        var finallyEnd = Instruction.Create(OpCodes.Endfinally);
        var afterFinally = Instruction.Create(OpCodes.Leave, ret);

        // Lock-free volatile fast path: if _done[groupId] != 0 -> return immediately.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, ret));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, doneField));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, ret));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, doneField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Bge, ret));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, doneField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelema, byteTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, ret));

        body.Instructions.Add(outerTryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, lockTaken));

        var innerTryStart = Instruction.Create(OpCodes.Ldsfld, lockField);
        body.Instructions.Add(innerTryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloca, lockTaken));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.MonitorEnter));

        // Re-check _done[groupId] under lock.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, doneField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelema, byteTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldind_U1));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, leaveInner));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, markDoneAndLeave));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Blt, markDoneAndLeave));

        // Resolve mapped module base; dynamic / LoadFromStream modules have HINSTANCE 0 or -1.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, declaringType));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.GetTypeFromHandle));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, refs.GetModule));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.GetHinstance));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, markDoneAndLeave));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, markDoneAndLeave));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsflda, blobField));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, blob));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.CountOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ReadInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, blobCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blobCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, markDoneAndLeave));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.FormatVersionOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ReadInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, formatVersion));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, formatVersion));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.FormatVersion));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, leaveInner));

        var rangeOk = Instruction.Create(OpCodes.Ldsfld, keyField);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blobCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, rangeOk));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.FailFast));

        // Lazily unmask _key once on first DecryptGroup call; persist _key BEFORE scrubbing _blob[24..56).
        body.Instructions.Add(rangeOk);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, keyBuf));
        var haveKey = Instruction.Create(OpCodes.Ldarg_0);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, haveKey));

        EmitUnmaskMasterKey(module, body, refs, blob, keyBuf, maskBuf, k, buildParams, bridgeUnmaskMethod);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeyOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.IntPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubPtr));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubLen));
        EmitVirtualProtectScrubRange(body, refs, virtualProtect, scrubPtr, scrubLen, k, oldProtect, restoredProtect);

        // Decrypt ONLY [startIndex .. startIndex + count) table entries and method bodies.
        body.Instructions.Add(haveKey);
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2EntrySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tableStartByte));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2EntrySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tableLen));

        EmitDecryptEntryTable(module, body, refs, blob, keyBuf, tableLen, table, k, keyByteMethod, buildParams, tableStartByte);
        EmitDecryptMethodBodiesLoop(
            body, refs, virtualProtect, keyByteMethod, readUInt32Method,
            addr, keyBuf, table, () => Instruction.Create(OpCodes.Ldarg_1),
            i, entryOff, rva, header, size, nonceLo, nonceHi,
            j, byteOff, plainByte, oldProtect, restoredProtect);

        // Scrub ONLY this group's 20-byte table entries [56 + startIndex * 20 .. 56 + (startIndex + count) * 20).
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2HeaderSize));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableStartByte));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.IntPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubPtr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubLen));
        EmitVirtualProtectScrubRange(body, refs, virtualProtect, scrubPtr, scrubLen, k, oldProtect, restoredProtect);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, table));

        // Track remaining groups; scrub _blob[16..56) and clear _key when the last group decrypts.
        var clearKeyDone = Instruction.Create(OpCodes.Ldloc, keyBuf);
        var clearFieldOnly = Instruction.Create(OpCodes.Ldsfld, keyField);
        var publishDone = Instruction.Create(OpCodes.Ldsfld, doneField);

        body.Instructions.Add(markDoneAndLeave);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, remainingGroupsField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, k));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Bgt, publishDone));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, clearKeyDone));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blobCount));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, clearKeyDone));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MagicLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.IntPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubPtr));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2HeaderSize - MethodEncryptionMetadata.MagicLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubLen));
        EmitVirtualProtectScrubRange(body, refs, virtualProtect, scrubPtr, scrubLen, k, oldProtect, restoredProtect);

        body.Instructions.Add(clearKeyDone);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, clearFieldOnly));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, keyBuf));

        body.Instructions.Add(clearFieldOnly);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, publishDone));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Stsfld, keyField));

        body.Instructions.Add(publishDone);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldelema, byteTypeRef));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Stind_I1));

        body.Instructions.Add(leaveInner);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, afterFinally));

        // Inner finally: unconditionally scrub temporary table, scrub unpersisted keyBuf, and release lock.
        body.Instructions.Add(finallyStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, finallyCheckKey));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, table));

        body.Instructions.Add(finallyCheckKey);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, finallyCheckLock));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, finallyCheckLock));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, keyBuf));

        body.Instructions.Add(finallyCheckLock);
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, finallyEnd));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, lockField));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.MonitorExit));
        body.Instructions.Add(finallyEnd);
        body.Instructions.Add(afterFinally);

        var catchDll = EmitPlatformNotSupportedCatch(body.Instructions, table, keyBuf, refs.ArrayClear, refs.PnsCtor, keyField);
        var catchEntry = EmitPlatformNotSupportedCatch(body.Instructions, table, keyBuf, refs.ArrayClear, refs.PnsCtor, keyField);
        body.Instructions.Add(ret);

        // Inner finally handler MUST precede outer catch handlers in ECMA-335 EH tables.
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = innerTryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = afterFinally
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = outerTryStart,
            TryEnd = catchDll,
            HandlerStart = catchDll,
            HandlerEnd = catchEntry,
            CatchType = refs.DllNotFound
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = outerTryStart,
            TryEnd = catchDll,
            HandlerStart = catchEntry,
            HandlerEnd = ret,
            CatchType = refs.EntryNotFound
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    private static MethodDef CreateDecryptBodies(
        ModuleDef module,
        TypeDef declaringType,
        FieldDef blobField,
        MethodDef virtualProtect,
        MethodDef keyByteMethod,
        MethodDef readUInt32Method,
        MethodEncryptionBuildParams buildParams,
        MethodDef? bridgeUnmaskMethod)
    {
        var method = new MethodDefUser(
            "DecryptBodies",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Assembly | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        method.Body = body;

        var refs = new MethodEncryptionRefs(module);

        var addr = new Local(module.CorLibTypes.IntPtr);
        var blob = new Local(module.CorLibTypes.IntPtr);
        var count = new Local(module.CorLibTypes.Int32);
        var formatVersion = new Local(module.CorLibTypes.Int32);
        var keyBuf = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var maskBuf = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var k = new Local(module.CorLibTypes.Int32);
        var tableLen = new Local(module.CorLibTypes.Int32);
        var table = new Local(new SZArraySig(module.CorLibTypes.Byte));
        var i = new Local(module.CorLibTypes.Int32);
        var entryOff = new Local(module.CorLibTypes.Int32);
        var rva = new Local(module.CorLibTypes.Int32);
        var header = new Local(module.CorLibTypes.Int32);
        var size = new Local(module.CorLibTypes.Int32);
        var nonceLo = new Local(module.CorLibTypes.UInt32);
        var nonceHi = new Local(module.CorLibTypes.UInt32);
        var j = new Local(module.CorLibTypes.Int32);
        var byteOff = new Local(module.CorLibTypes.Int32);
        var plainByte = new Local(module.CorLibTypes.Int32);
        var oldProtect = new Local(module.CorLibTypes.UInt32);
        var restoredProtect = new Local(module.CorLibTypes.UInt32);
        var scrubPtr = new Local(module.CorLibTypes.IntPtr);
        var scrubLen = new Local(module.CorLibTypes.Int32);

        foreach (var local in new[]
                 {
                     addr, blob, count, formatVersion, keyBuf, maskBuf, k, tableLen, table,
                     i, entryOff, rva, header, size, nonceLo, nonceHi, j,
                     byteOff, plainByte, oldProtect, restoredProtect, scrubPtr, scrubLen
                 })
        {
            body.Variables.Add(local);
        }

        var tryStart = Instruction.Create(OpCodes.Ldtoken, declaringType);
        var ret = Instruction.Create(OpCodes.Ret);
        var leaveEnd = Instruction.Create(OpCodes.Leave, ret);

        body.Instructions.Add(tryStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.GetTypeFromHandle));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, refs.GetModule));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.GetHinstance));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveEnd));
        // Marshal.GetHINSTANCE returns -1 for a dynamic module. That is not a mapped image.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, addr));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        body.Instructions.Add(Instruction.Create(OpCodes.Beq, leaveEnd));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldsflda, blobField));
        body.Instructions.Add(Instruction.Create(OpCodes.Conv_U));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, blob));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.CountOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ReadInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, count));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, count));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ble, leaveEnd));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.FormatVersionOffset));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ReadInt32));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, formatVersion));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, formatVersion));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.FormatVersion));
        body.Instructions.Add(Instruction.Create(OpCodes.Bne_Un, leaveEnd));

        // Unmask masterKey from _blob[24..55] using the per-build random 32-byte keyMask.
        EmitUnmaskMasterKey(module, body, refs, blob, keyBuf, maskBuf, k, buildParams, bridgeUnmaskMethod);

        // Decrypt the count * 20 entry table into local byte[] table.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, count));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2EntrySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, tableLen));
        EmitDecryptEntryTable(module, body, refs, blob, keyBuf, tableLen, table, k, keyByteMethod, buildParams, tableStartByte: null);

        // Decrypt each method body using its per-method nonce.
        EmitDecryptMethodBodiesLoop(
            body, refs, virtualProtect, keyByteMethod, readUInt32Method,
            addr, keyBuf, table, () => Instruction.Create(OpCodes.Ldloc, count),
            i, entryOff, rva, header, size, nonceLo, nonceHi,
            j, byteOff, plainByte, oldProtect, restoredProtect);

        // Scrub _blob[16 .. 56 + count * 20), temporary decrypted table, and masterKey in memory.
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, blob));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MagicLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.IntPtrAdd));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubPtr));

        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.V2HeaderSize - MethodEncryptionMetadata.MagicLength));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, scrubLen));
        EmitVirtualProtectScrubRange(body, refs, virtualProtect, scrubPtr, scrubLen, k, oldProtect, restoredProtect);

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, table));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLen));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBuf));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.CreateLdcI4(MethodEncryptionMetadata.MasterKeySize));
        body.Instructions.Add(Instruction.Create(OpCodes.Call, refs.ArrayClear));

        body.Instructions.Add(leaveEnd);
        var catchDll = EmitPlatformNotSupportedCatch(body.Instructions, table, keyBuf, refs.ArrayClear, refs.PnsCtor, keyField: null);
        var catchEntry = EmitPlatformNotSupportedCatch(body.Instructions, table, keyBuf, refs.ArrayClear, refs.PnsCtor, keyField: null);
        body.Instructions.Add(ret);

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchDll,
            HandlerStart = catchDll,
            HandlerEnd = catchEntry,
            CatchType = refs.DllNotFound
        });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchDll,
            HandlerStart = catchEntry,
            HandlerEnd = ret,
            CatchType = refs.EntryNotFound
        });

        body.UpdateInstructionOffsets();
        return method;
    }

    private static Instruction EmitPlatformNotSupportedCatch(
        IList<Instruction> instructions,
        Local tableLocal,
        Local keyBufLocal,
        IMethod arrayClear,
        IMethod pnsCtor,
        FieldDef? keyField)
    {
        var catchStart = Instruction.Create(OpCodes.Pop);
        var clearKeyStart = Instruction.Create(OpCodes.Ldloc, keyBufLocal);
        var clearKeyFieldStart = keyField is not null ? Instruction.Create(OpCodes.Ldsfld, keyField) : null;
        var throwStart = Instruction.Create(OpCodes.Newobj, pnsCtor);

        instructions.Add(catchStart);
        instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLocal));
        instructions.Add(Instruction.Create(OpCodes.Brfalse, clearKeyStart));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, tableLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldlen));
        instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        instructions.Add(Instruction.Create(OpCodes.Call, arrayClear));

        instructions.Add(clearKeyStart);
        instructions.Add(Instruction.Create(OpCodes.Brfalse, clearKeyFieldStart ?? throwStart));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBufLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        instructions.Add(Instruction.Create(OpCodes.Ldloc, keyBufLocal));
        instructions.Add(Instruction.Create(OpCodes.Ldlen));
        instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        instructions.Add(Instruction.Create(OpCodes.Call, arrayClear));

        if (clearKeyFieldStart is not null && keyField is not null)
        {
            instructions.Add(clearKeyFieldStart);
            instructions.Add(Instruction.Create(OpCodes.Brfalse, throwStart));
            instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
            instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            instructions.Add(Instruction.Create(OpCodes.Ldsfld, keyField));
            instructions.Add(Instruction.Create(OpCodes.Ldlen));
            instructions.Add(Instruction.Create(OpCodes.Conv_I4));
            instructions.Add(Instruction.Create(OpCodes.Call, arrayClear));
            instructions.Add(Instruction.Create(OpCodes.Ldnull));
            instructions.Add(Instruction.Create(OpCodes.Stsfld, keyField));
        }

        instructions.Add(throwStart);
        instructions.Add(Instruction.Create(OpCodes.Throw));
        return catchStart;
    }
}
