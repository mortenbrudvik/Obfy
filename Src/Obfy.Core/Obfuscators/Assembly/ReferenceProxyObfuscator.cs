using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Replaces direct call/callvirt targets with static <c>calli</c> trampolines so call sites no
/// longer reference the original method token. In-module calls are proxied when
/// <see cref="ProtectionSettings.ReferenceProxy"/> is on. Out-of-module calls (BCL and third-party)
/// are proxied only when <see cref="ProtectionSettings.ProxyExternalCalls"/> is also on;
/// compiler and interop types (including nested types), pointers, generics and
/// <c>constrained.</c> sites are skipped. An instance call is proxied only when the receiver is a
/// known reference type or a known value type; a value-type receiver is passed by reference.
/// Private, protected, and private-protected methods, and methods whose declaring type is not
/// visible to a sibling type, are trampolined from a nested type of the declaring type so
/// <c>ldftn</c> is legal. External proxies are keyed by assembly identity.
/// </summary>
public class ReferenceProxyObfuscator : IObfuscator
{
    private readonly ILogger<ReferenceProxyObfuscator> _logger;

    public ReferenceProxyObfuscator(ILogger<ReferenceProxyObfuscator> logger)
    {
        _logger = logger;
    }

    public string Name => "ReferenceProxy";

    public int Priority => (int)ObfuscationPhase.ReferenceProxy;

    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    public bool IsEnabled(ObfySettings settings) => settings.Protection.ReferenceProxy;

    private const int ModuleProxyBucketCount = 4;

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var stats = new ObfuscationStatistics();
        var buildSalt = RandomNumberGenerator.GetBytes(32);

        try
        {
            var buckets = CreateModuleBuckets();
            var dispersalTargets = CollectDispersalTargets(module, context);
            var containerPool = BuildContainerPool(buckets, dispersalTargets);
            var nestedProxies = new Dictionary<TypeDef, TypeDef>();
            var proxies = new Dictionary<string, ProxyEntry>(StringComparer.Ordinal);
            var generatedProxies = new HashSet<MethodDef>();
            var receivers = ReceiverIndex.Build(module);
            var created = 0;

            var rewriteXaml = context.Settings.SymbolRenaming.Enabled && context.Settings.SymbolRenaming.RewriteXaml;
            foreach (var type in module.GetTypes().ToList())
            {
                // Do not rewrite calls inside helper types. CanProxy also rejects Vm.Run/Init
                // so the interpreter entry stays a direct call; other helper entry points
                // (decryptors) remain proxyable from user IL.
                if (RuntimeInjection.IsInjectedHelper(context, type))
                    continue;
                if (IsRefProxyType(type))
                    continue;
                if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                    continue;

                foreach (var method in type.Methods.ToList())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generatedProxies.Contains(method))
                        continue;
                    if (!method.HasBody)
                        continue;
                    if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                        continue;

                    var preserveDataContextNewobj = rewriteXaml && MethodCallsSetDataContext(method);
                    var modified = false;
                    var maxAddedDummyArgs = 0;
                    var localPool = new Dictionary<TypeSig, List<Local>>(TypeSigEqualityComparer.Instance);
                    var instructions = method.Body.Instructions;
                    for (var i = 0; i < instructions.Count; i++)
                    {
                        var instr = instructions[i];
                        var isNewobj = instr.OpCode == OpCodes.Newobj;
                        var isVirt = instr.OpCode == OpCodes.Callvirt;
                        if (!isNewobj && !isVirt && instr.OpCode != OpCodes.Call)
                            continue;
                        if (preserveDataContextNewobj && isNewobj)
                            continue;
                        // constrained./tail./unaligned./readonly. may only prefix the following call/callvirt/newobj.
                        if (i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1]))
                            continue;
                        if (instr.Operand is not IMethod called)
                            continue;

                        var eligible = isNewobj
                            ? CanProxyConstructor(called, module, context, receivers)
                            : CanProxy(called, module, context, receivers, isVirt);
                        if (!eligible)
                            continue;

                        var home = ClassifyProxy(called, module, context);
                        if (home == ProxyHome.Skip)
                            continue;

                        var key = ProxyKey(called, instr.OpCode.Code);
                        if (!proxies.TryGetValue(key, out var entry))
                        {
                            var realParamTypes = TryBuildRealParamTypes(called, isNewobj, receivers);
                            if (realParamTypes == null)
                                continue;

                            var layout = ProxyLayout.Create(realParamTypes, key, buildSalt);
                            MethodDef? proxy;
                            int? dummyFoldKey = null;

                            if (home == ProxyHome.Nested)
                            {
                                var declaring = called.ResolveMethodDef()!.DeclaringType;
                                var existingNested = FindNestedProxyType(declaring, nestedProxies);
                                var methodName = NextUniqueProxyName(existingNested, isNewobj ? "F" : "P");

                                proxy = isNewobj
                                    ? CreateConstructorFactory(called, methodName, module, layout, realParamTypes)
                                    : CreateProxy(
                                        called,
                                        isVirt,
                                        methodName,
                                        receivers,
                                        module,
                                        bucket: null,
                                        usePointerTable: false,
                                        layout,
                                        realParamTypes,
                                        out dummyFoldKey);

                                if (proxy == null)
                                    continue;

                                var owner = existingNested ?? CreateNestedProxyType(declaring, module, nestedProxies, context);
                                owner.Methods.Add(proxy);
                            }
                            else
                            {
                                var slot = PeekContainerSlot(containerPool);
                                var hostType = slot.DispersedOwner ?? slot.PointerBucket.Type;
                                var methodName = NextUniqueProxyName(hostType, isNewobj ? "F" : "P");
                                var usePointerTable = false;

                                if (isNewobj)
                                {
                                    proxy = CreateConstructorFactory(called, methodName, module, layout, realParamTypes);
                                }
                                else
                                {
                                    var resolved = called.ResolveMethodDef();
                                    var inModule = resolved != null && resolved.Module == module;
                                    usePointerTable = inModule &&
                                                      context.Settings.RuntimeProfile == RuntimeProfile.Default;
                                    proxy = CreateProxy(
                                        called,
                                        isVirt,
                                        methodName,
                                        receivers,
                                        module,
                                        slot.PointerBucket,
                                        usePointerTable,
                                        layout,
                                        realParamTypes,
                                        out dummyFoldKey);
                                }

                                if (proxy == null)
                                    continue;

                                slot.Used = true;
                                TypeDef owner;
                                if (slot.DispersedOwner != null)
                                {
                                    owner = slot.DispersedOwner;
                                    if (usePointerTable && slot.PointerBucket.PointerEntries.Count > 0)
                                    {
                                        EnsureBucketType(slot.PointerBucket, module, context);
                                        slot.PointerBucket.HasExternalReaders = true;
                                    }
                                }
                                else
                                {
                                    owner = EnsureBucketType(slot.PointerBucket, module, context);
                                }

                                owner.Methods.Add(proxy);
                            }

                            generatedProxies.Add(proxy);
                            entry = new ProxyEntry(proxy, layout, realParamTypes, dummyFoldKey);
                            proxies[key] = entry;
                            created++;
                        }

                        var inserted = RewriteCallSite(
                            method.Body,
                            i,
                            entry.Proxy,
                            entry.Layout,
                            entry.RealParamTypes,
                            entry.DummyFoldKey,
                            localPool,
                            out var addedDummyArgs);
                        if (addedDummyArgs > maxAddedDummyArgs)
                            maxAddedDummyArgs = addedDummyArgs;
                        i += inserted;
                        modified = true;
                        stats.ProtectionsApplied++;
                    }

                    if (modified)
                    {
                        method.Body.SimplifyBranches();
                        if (method.Body.MaxStack == 0)
                        {
                            method.Body.KeepOldMaxStack = false;
                        }
                        else if (method.Body.KeepOldMaxStack)
                        {
                            method.Body.MaxStack = (ushort)Math.Min(
                                ushort.MaxValue,
                                method.Body.MaxStack + maxAddedDummyArgs);
                        }

                        method.Body.OptimizeBranches();
                        method.Body.UpdateInstructionOffsets();
                    }
                }
            }

            FinalizeModuleBuckets(buckets, module);

            _logger.LogInformation("Created {Count} reference proxies", created);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Reference proxy injection failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Reference proxy injection failed: {ex.Message}", ex));
        }
    }

    private sealed record ProxyEntry(
        MethodDef Proxy,
        ProxyLayout Layout,
        List<TypeSig> RealParamTypes,
        int? DummyFoldKey);

    private sealed class ModuleProxyBucket(string name, int mask)
    {
        public string Name { get; } = name;
        public int Mask { get; } = mask;
        public TypeDef? Type { get; set; }
        public FieldDef? FtnField { get; set; }
        public FieldDef? MaskField { get; set; }
        public bool HasExternalReaders { get; set; }
        public List<(IMethod Target, Instruction IndexInstr, int DummyFoldKey)> PointerEntries { get; } = new();
    }

    private sealed class ProxyContainerSlot(ModuleProxyBucket pointerBucket, TypeDef? dispersedOwner)
    {
        public ModuleProxyBucket PointerBucket { get; } = pointerBucket;
        public TypeDef? DispersedOwner { get; } = dispersedOwner;
        public bool Used { get; set; }
    }

    private static int NextCsprngInt32() =>
        BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));

    private static ModuleProxyBucket[] CreateModuleBuckets()
    {
        var buckets = new ModuleProxyBucket[ModuleProxyBucketCount];
        for (var i = 0; i < ModuleProxyBucketCount; i++)
        {
            var name = i == 0 ? "<RefProxy>" : $"<RefProxy{i}>";
            buckets[i] = new ModuleProxyBucket(name, RandomNumberGenerator.GetInt32(0x1000, int.MaxValue));
        }
        return buckets;
    }

    private static List<TypeDef> CollectDispersalTargets(ModuleDef module, PipelineContext context)
    {
        var targets = new List<TypeDef>();
        foreach (var type in module.GetTypes())
        {
            if (IsEligibleDispersalTarget(type, context))
                targets.Add(type);
        }
        return targets;
    }

    private static bool IsEligibleDispersalTarget(TypeDef type, PipelineContext context)
    {
        if (type.IsGlobalModuleType)
            return false;
        if (!type.IsNotPublic && !type.IsNestedAssembly)
            return false;
        if (!VisibleToModuleProxy(type))
            return false;
        if (type.IsInterface || type.IsValueType || type.IsImport)
            return false;
        if (type.FindStaticConstructor() is not null)
            return false;
        if (DeclaringTypeIsGeneric(type))
            return false;
        if (HasSpecialOrCompilerGeneratedAncestor(type))
            return false;
        if (RuntimeInjection.IsInjectedHelper(context, type) ||
            ObfuscatorHelpers.IsRuntimeHelper(type) ||
            ObfuscatorHelpers.IsPinnedAttributeType(type) ||
            IsRefProxyType(type) ||
            ObfuscatorHelpers.IsDelegateType(type))
            return false;
        if (type.Name.String.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal))
            return false;
        if (context.XamlExcludedTypes.Contains(type.FullName))
            return false;
        if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings) ||
            ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.All, context.Warnings))
            return false;
        if (ObfuscatorHelpers.IsComVisibleTrue(type) ||
            PlatformExclusions.ShouldPreserveTypeNameForProfile(type, context.Settings.RuntimeProfile))
            return false;

        return true;
    }

    private static bool HasSpecialOrCompilerGeneratedAncestor(TypeDef? type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (current.IsSpecialName || current.IsRuntimeSpecialName)
                return true;
            if (ObfuscatorHelpers.IsCompilerGenerated(current))
                return true;
        }
        return false;
    }

    private static List<ProxyContainerSlot> BuildContainerPool(
        ModuleProxyBucket[] buckets,
        List<TypeDef> dispersalTargets)
    {
        var pool = new List<ProxyContainerSlot>(buckets.Length + dispersalTargets.Count);
        var max = Math.Max(buckets.Length, dispersalTargets.Count);
        for (var i = 0; i < max; i++)
        {
            if (i < buckets.Length)
                pool.Add(new ProxyContainerSlot(buckets[i], dispersedOwner: null));
            if (i < dispersalTargets.Count)
                pool.Add(new ProxyContainerSlot(buckets[i % buckets.Length], dispersalTargets[i]));
        }
        return pool;
    }

    private static ProxyContainerSlot PeekContainerSlot(List<ProxyContainerSlot> pool)
    {
        for (var i = 0; i < pool.Count; i++)
        {
            if (!pool[i].Used)
                return pool[i];
        }

        return pool[RandomNumberGenerator.GetInt32(pool.Count)];
    }

    private static string NextUniqueProxyName(TypeDef? owner, string prefix)
    {
        if (owner == null)
            return prefix + "0";

        var index = owner.Methods.Count;
        while (true)
        {
            var candidate = prefix + index;
            var exists = false;
            foreach (var existing in owner.Methods)
            {
                if (string.Equals(existing.Name?.String, candidate, StringComparison.Ordinal))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
                return candidate;
            index++;
        }
    }

    private static TypeDef EnsureBucketType(ModuleProxyBucket bucket, ModuleDef module, PipelineContext context)
    {
        if (bucket.Type != null)
            return bucket.Type;

        var proxyType = new TypeDefUser(
            "Obfy.Runtime",
            bucket.Name,
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract
        };
        RuntimeInjection.AddType(context, proxyType);
        bucket.Type = proxyType;
        return proxyType;
    }

    private static void EnsurePointerTableFields(ModuleProxyBucket bucket, ModuleDef module)
    {
        if (bucket.FtnField != null && bucket.MaskField != null)
            return;

        bucket.FtnField = new FieldDefUser(
            "_ftn",
            new FieldSig(new SZArraySig(module.CorLibTypes.IntPtr)),
            FieldAttributes.Private | FieldAttributes.Static);
        bucket.MaskField = new FieldDefUser(
            "_fm",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Private | FieldAttributes.Static);
    }

    private static void FinalizeModuleBuckets(ModuleProxyBucket[] buckets, ModuleDef module)
    {
        foreach (var bucket in buckets)
        {
            if (bucket.Type == null || bucket.PointerEntries.Count == 0)
                continue;

            var count = bucket.PointerEntries.Count;
            var perm = new int[count];
            for (var i = 0; i < count; i++)
                perm[i] = i;
            for (var i = count - 1; i > 0; i--)
            {
                var j = RandomNumberGenerator.GetInt32(i + 1);
                (perm[i], perm[j]) = (perm[j], perm[i]);
            }

            var targetBySlot = new IMethod[count];
            for (var i = 0; i < count; i++)
            {
                var slot = perm[i];
                var (target, indexInstr, dummyFoldKey) = bucket.PointerEntries[i];
                targetBySlot[slot] = target;
                ObfuscatorHelpers.SetLdcI4(indexInstr, slot ^ bucket.Mask ^ dummyFoldKey);
            }

            if (bucket.HasExternalReaders)
            {
                bucket.FtnField!.Access = FieldAttributes.Assembly;
                bucket.MaskField!.Access = FieldAttributes.Assembly;
            }

            bucket.Type.Fields.Add(bucket.FtnField!);
            bucket.Type.Fields.Add(bucket.MaskField!);

            var cctor = new MethodDefUser(
                ".cctor",
                MethodSig.CreateStatic(module.CorLibTypes.Void),
                MethodImplAttributes.IL,
                MethodAttributes.Private | MethodAttributes.Static |
                MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
            var body = new CilBody
            {
                InitLocals = true,
                KeepOldMaxStack = false,
                MaxStack = 8
            };
            cctor.Body = body;
            bucket.Type.Methods.Add(cctor);

            // AUD-017: Shuffle slot initialization order and flatten the pointer-table .cctor into a CFF state machine.
            var arrLocal = new Local(new SZArraySig(module.CorLibTypes.IntPtr));
            body.Variables.Add(arrLocal);

            var writeOrder = new int[count];
            for (var i = 0; i < count; i++)
                writeOrder[i] = i;
            for (var i = count - 1; i > 0; i--)
            {
                var j = RandomNumberGenerator.GetInt32(i + 1);
                (writeOrder[i], writeOrder[j]) = (writeOrder[j], writeOrder[i]);
            }

            var blockBodies = new List<List<Instruction>>(count + 2);
            blockBodies.Add(
            [
                Instruction.CreateLdcI4(bucket.Mask),
                Instruction.Create(OpCodes.Stsfld, bucket.MaskField!),
                Instruction.CreateLdcI4(count),
                Instruction.Create(OpCodes.Newarr, module.CorLibTypes.IntPtr.TypeDefOrRef),
                Instruction.Create(OpCodes.Stloc, arrLocal)
            ]);

            var chunkSize = count > 24 ? 2 : 1;
            for (var idx = 0; idx < count; idx += chunkSize)
            {
                var block = new List<Instruction>(chunkSize * 4);
                var end = Math.Min(count, idx + chunkSize);
                for (var k = idx; k < end; k++)
                {
                    var slot = writeOrder[k];
                    block.Add(Instruction.Create(OpCodes.Ldloc, arrLocal));
                    block.Add(Instruction.CreateLdcI4(slot));
                    block.Add(Instruction.Create(OpCodes.Ldftn, targetBySlot[slot]));
                    block.Add(Instruction.Create(OpCodes.Stelem_I));
                }
                blockBodies.Add(block);
            }

            blockBodies.Add(
            [
                Instruction.Create(OpCodes.Ldloc, arrLocal),
                Instruction.Create(OpCodes.Stsfld, bucket.FtnField!),
                Instruction.Create(OpCodes.Ret)
            ]);

            var exits = new List<ControlFlowFlattener.BlockExit>(blockBodies.Count);
            for (var b = 0; b < blockBodies.Count; b++)
            {
                exits.Add(b + 1 < blockBodies.Count
                    ? new ControlFlowFlattener.BlockExit(ControlFlowFlattener.BlockExitKind.Fallthrough, TargetBlock: b + 1)
                    : new ControlFlowFlattener.BlockExit(ControlFlowFlattener.BlockExitKind.ReturnOrThrow));
            }

            var flattenRng = new Random(NextCsprngInt32());
            ControlFlowFlattener.FlattenPreparedBlocks(cctor, blockBodies, exits, flattenRng);
            body.SimplifyBranches();
            body.OptimizeBranches();
            body.UpdateInstructionOffsets();
        }
    }

    private static bool IsRefProxyType(TypeDef type) =>
        type.Name == "<RefProxy>" ||
        (type.Namespace == "Obfy.Runtime" &&
         type.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal));

    private static bool IsRefProxyTypeName(ITypeDefOrRef type) =>
        type.Name?.String == "<RefProxy>" ||
        (type.Namespace == "Obfy.Runtime" &&
         (type.Name?.String.StartsWith("<RefProxy", StringComparison.Ordinal) ?? false));

    private enum ProxyHome { Skip, Module, Nested }

    private static ProxyHome ClassifyProxy(IMethod called, ModuleDef module, PipelineContext context)
    {
        var resolved = called.ResolveMethodDef();
        var inModule = resolved != null && resolved.Module == module;
        if (!inModule)
        {
            if (resolved == null)
                return ProxyHome.Module;
            return CanReachFromModuleProxy(resolved, module) ? ProxyHome.Module : ProxyHome.Skip;
        }

        // A public method of a private nested type is still invisible to Obfy.Runtime.<RefProxy>.
        // The trampoline has to live inside the declaring type, or the call stays direct.
        if (NeedsNestedHome(resolved!))
        {
            // A nested trampoline inside an open generic type is not a stable ldftn target.
            // Leave the direct call so the original method still runs.
            if (DeclaringTypeIsGeneric(resolved!.DeclaringType))
                return ProxyHome.Skip;
            if (!ObfuscationAttributeRules.AllowType(resolved.DeclaringType, context.Settings, ObfuscationFeature.All, context.Warnings) ||
                ObfuscationAttributeRules.IsExcluded(resolved.DeclaringType, ObfuscationFeature.All, context.Warnings))
                return ProxyHome.Skip;
            return ProxyHome.Nested;
        }

        return ProxyHome.Module;
    }

    private static bool NeedsNestedHome(MethodDef method)
    {
        var access = AccessOf(method);
        if (access is MethodAttributes.Private or MethodAttributes.Family or MethodAttributes.FamANDAssem)
            return true;

        return !VisibleToModuleProxy(method.DeclaringType);
    }

    /// <summary>
    /// A top-level sibling can see public and assembly types, and nested types that are themselves
    /// public or assembly, as long as every enclosing type is too. Private, protected and
    /// private-protected nested types are visible only from inside the enclosing type.
    /// </summary>
    private static bool VisibleToModuleProxy(TypeDef? type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (current.DeclaringType == null)
                return true;

            var visibility = current.Attributes & TypeAttributes.VisibilityMask;
            if (visibility is TypeAttributes.NestedPrivate
                or TypeAttributes.NestedFamily
                or TypeAttributes.NestedFamANDAssem)
                return false;
        }

        return true;
    }

    private static bool CanReachFromModuleProxy(MethodDef resolved, ModuleDef module)
    {
        var sameAssembly = SameAssembly(resolved.Module, module);
        var access = AccessOf(resolved);
        var methodReachable = sameAssembly
            ? access is MethodAttributes.Public or MethodAttributes.Assembly or MethodAttributes.FamORAssem
            : access == MethodAttributes.Public;
        if (!methodReachable)
            return false;

        for (var current = resolved.DeclaringType; current != null; current = current.DeclaringType)
        {
            if (current.DeclaringType == null)
            {
                if (!sameAssembly && !current.IsPublic)
                    return false;
            }
            else if (sameAssembly)
            {
                var visibility = current.Attributes & TypeAttributes.VisibilityMask;
                if (visibility is TypeAttributes.NestedPrivate
                    or TypeAttributes.NestedFamily
                    or TypeAttributes.NestedFamANDAssem)
                    return false;
            }
            else if (!current.IsNestedPublic)
            {
                return false;
            }
        }

        return true;
    }

    private static MethodAttributes AccessOf(MethodDef method) =>
        method.Attributes & MethodAttributes.MemberAccessMask;

    private static bool SameAssembly(ModuleDef left, ModuleDef right)
    {
        if (ReferenceEquals(left.Assembly, right.Assembly) && left.Assembly != null)
            return true;

        var leftName = left.Assembly?.Name?.String;
        var rightName = right.Assembly?.Name?.String;
        return leftName != null &&
               rightName != null &&
               string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool DeclaringTypeIsGeneric(TypeDef? type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (current.HasGenericParameters)
                return true;
        }

        return false;
    }

    private static TypeDef? FindNestedProxyType(TypeDef declaring, Dictionary<TypeDef, TypeDef> cache)
    {
        if (cache.TryGetValue(declaring, out var existing))
            return existing;

        foreach (var nested in declaring.NestedTypes)
        {
            if (nested.Name == "<RefProxy>")
            {
                cache[declaring] = nested;
                return nested;
            }
        }

        return null;
    }

    private static TypeDef CreateNestedProxyType(
        TypeDef declaring, ModuleDef module, Dictionary<TypeDef, TypeDef> cache, PipelineContext context)
    {
        var created = new TypeDefUser(
            UTF8String.Empty,
            "<RefProxy>",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NestedAssembly | TypeAttributes.Sealed | TypeAttributes.Abstract | TypeAttributes.BeforeFieldInit
        };
        declaring.NestedTypes.Add(created);
        RuntimeInjection.Register(context, created);
        cache[declaring] = created;
        return created;
    }

    /// <summary>
    /// <see cref="IMethod.FullName"/> is not assembly-qualified. Two external methods that share
    /// a display name must not share a trampoline.
    /// </summary>
    private static string ProxyKey(IMethod called, Code code) =>
        ScopeKey(called) + "|" + called.FullName + "|" + (int)code;

    private static string ScopeKey(IMethod called)
    {
        var declaring = called.DeclaringType;
        if (declaring == null)
            return "";

        if (declaring.Scope is AssemblyRef assemblyRef && !UTF8String.IsNullOrEmpty(assemblyRef.Name))
            return assemblyRef.FullName;

        var defined = declaring.DefinitionAssembly;
        if (defined != null && !UTF8String.IsNullOrEmpty(defined.Name))
            return defined.FullName;

        if (declaring.Scope is ModuleRef moduleRef)
            return "module:" + moduleRef.Name;

        return declaring.Scope?.ToString() ?? "";
    }

    private static bool CanProxy(
        IMethod called, ModuleDef module, PipelineContext context, ReceiverIndex receivers, bool virtualCall)
    {
        if (called.Name == ".ctor" || called.Name == ".cctor")
            return false;
        if (!CanProxyCommon(called, module, context, out var resolved, out _))
            return false;

        // The call site pushes an object reference for a class and a managed pointer for a value
        // type. The trampoline can repeat that only when the kind is known. callvirt on a value
        // type needs a constrained. prefix, which is not a legal ldvirtftn. Unresolved callvirt
        // targets cannot be checked for IsVirtual (ECMA-335 III.4.18 forbids ldvirtftn on
        // non-virtual methods such as string.Length), so skip them rather than emitting invalid IL.
        if (called.MethodSig!.HasThis)
        {
            var kind = receivers.KindOf(called.DeclaringType);
            if (kind != ReceiverKind.Reference && kind != ReceiverKind.ValueType)
                return false;
            if (virtualCall && kind == ReceiverKind.ValueType)
                return false;
            if (virtualCall && resolved == null)
                return false;
        }

        return true;
    }

    private static bool CanProxyConstructor(
        IMethod called, ModuleDef module, PipelineContext context, ReceiverIndex receivers)
    {
        if (called.Name != ".ctor")
            return false;
        if (!CanProxyCommon(called, module, context, out _, out var declaringType))
            return false;
        var sig = called.MethodSig!;
        if (!sig.HasThis)
            return false;
        // Delegate constructors take (object, IntPtr) and must stay paired with their preceding
        // ldftn/ldvirtftn per ECMA-335 III.4.21, even when the delegate TypeRef is unresolved.
        if (IsDelegateConstructorSignature(sig))
            return false;

        var kind = receivers.KindOf(called.DeclaringType);
        if (kind != ReceiverKind.Reference)
            return false;

        if (declaringType != null)
        {
            if (declaringType.IsValueType || declaringType.IsAbstract)
                return false;
            if (IsExcludedConstructorHierarchy(declaringType))
                return false;
        }
        else
        {
            var shortName = called.DeclaringType!.Name?.String ?? "";
            if (shortName.EndsWith("Attribute", StringComparison.Ordinal) ||
                shortName.EndsWith("Exception", StringComparison.Ordinal) ||
                shortName.EndsWith("Delegate", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return !IsExcludedCtorTypeName(called.DeclaringType!.FullName);
    }

    private static bool IsDelegateConstructorSignature(MethodBaseSig sig) =>
        sig.Params.Count == 2 &&
        sig.Params[0]?.RemovePinnedAndModifiers()?.ElementType == ElementType.Object &&
        sig.Params[1]?.RemovePinnedAndModifiers()?.ElementType == ElementType.I;

    private static bool CanProxyCommon(
        IMethod called,
        ModuleDef module,
        PipelineContext context,
        out MethodDef? resolved,
        out TypeDef? declaringType)
    {
        resolved = null;
        declaringType = null;

        if (called.MethodSig == null)
            return false;
        if (called.MethodSig.Params.Count > 16)
            return false;
        // The trampoline and its calli use the default managed convention; a vararg call site
        // (sentinel + trailing args) cannot be forwarded that way, in or out of this module.
        if (IsVarArg(called.MethodSig))
            return false;
        if (HasOpenGeneric(called))
            return false;
        if (called.DeclaringType == null)
            return false;
        if (IsRefProxyTypeName(called.DeclaringType))
            return false;

        resolved = called.ResolveMethodDef();
        if (context.Settings.SymbolRenaming.Enabled &&
            context.Settings.SymbolRenaming.RewriteXaml &&
            IsProtectedXamlCall(called, resolved))
        {
            return false;
        }

        declaringType = resolved?.DeclaringType ?? called.DeclaringType.ResolveTypeDef();
        if (declaringType is not null &&
            (RuntimeInjection.IsInterpreter(context, declaringType) ||
             (declaringType.Name == "Vm" &&
              (declaringType.Namespace == "Obfy.Runtime" || ObfuscatorHelpers.IsRuntimeHelper(declaringType)))))
            return false;

        var inModule = resolved != null && resolved.Module == module;
        if (!inModule)
        {
            if (!context.Settings.Protection.ProxyExternalCalls)
                return false;
            if (IsUnsafeExternal(called))
                return false;
        }
        else if (resolved!.IsPinvokeImpl || resolved.IsNative)
        {
            return false;
        }

        return true;
    }

    private static bool IsExcludedConstructorHierarchy(TypeDef type)
    {
        TypeDef? current = type;
        for (var depth = 0; current != null && depth < 16; depth++)
        {
            if (IsExcludedCtorTypeName(current.FullName))
                return true;

            var baseType = current.BaseType;
            if (baseType == null)
                break;
            if (IsExcludedCtorTypeName(baseType.FullName))
                return true;

            current = baseType.ResolveTypeDef();
        }

        return false;
    }

    private static bool IsExcludedCtorTypeName(string? fullName) => fullName is
        "System.ValueType" or
        "System.Enum" or
        "System.Attribute" or
        "System.Exception" or
        "System.Delegate" or
        "System.MulticastDelegate";

    private static readonly HashSet<string> XamlDependencyPropertyRegisterMethods = new(StringComparer.Ordinal)
    {
        "Register",
        "RegisterReadOnly",
        "RegisterAttached",
        "RegisterAttachedReadOnly"
    };

    private static bool MethodCallsSetDataContext(MethodDef method)
    {
        if (!method.HasBody)
            return false;

        foreach (var instr in method.Body.Instructions)
        {
            if (instr.OpCode.Code is Code.Call or Code.Callvirt &&
                instr.Operand is IMethod callee &&
                string.Equals(callee.Name?.String, "set_DataContext", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProtectedXamlCall(IMethod called, MethodDef? resolved)
    {
        var unwrapped = called is MethodSpec spec ? spec.Method : called;
        var declFullName = unwrapped.DeclaringType?.FullName;
        var methodName = unwrapped.Name?.String;

        if (string.Equals(methodName, "set_DataContext", StringComparison.Ordinal))
            return true;

        if (string.Equals(declFullName, "System.Type", StringComparison.Ordinal) &&
            string.Equals(methodName, "GetTypeFromHandle", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(declFullName, "System.Windows.DependencyProperty", StringComparison.Ordinal) &&
            methodName is not null &&
            XamlDependencyPropertyRegisterMethods.Contains(methodName))
        {
            return true;
        }

        if (string.Equals(declFullName, "System.Windows.EventManager", StringComparison.Ordinal) &&
            string.Equals(methodName, "RegisterRoutedEvent", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(methodName, ".ctor", StringComparison.Ordinal) &&
            (string.Equals(declFullName, "System.ComponentModel.PropertyChangedEventArgs", StringComparison.Ordinal) ||
             string.Equals(declFullName, "System.ComponentModel.PropertyChangingEventArgs", StringComparison.Ordinal)))
        {
            return true;
        }

        var targetDef = resolved ?? unwrapped as MethodDef ?? (unwrapped as MemberRef)?.ResolveMethod();
        if (targetDef is { ParamDefs.Count: > 0 })
        {
            foreach (var paramDef in targetDef.ParamDefs)
            {
                if (paramDef.Sequence < 1)
                    continue;
                foreach (var attr in paramDef.CustomAttributes)
                {
                    if (string.Equals(attr.TypeFullName, "System.Runtime.CompilerServices.CallerMemberNameAttribute", StringComparison.Ordinal))
                        return true;
                }
            }
        }

        return false;
    }

    private static bool IsUnsafeExternal(IMethod called)
    {
        if (IsCompilerOrInterop(called.DeclaringType))
            return true;

        if (IsCallerSensitiveOrStackWalking(called))
            return true;

        var sig = called.MethodSig!;
        if (IsVarArg(sig))
            return true;
        if (IsPointerLike(sig.RetType))
            return true;
        foreach (var p in sig.Params)
        {
            if (IsPointerLike(p))
                return true;
        }

        return false;
    }

    private static bool IsCallerSensitiveOrStackWalking(IMethod called)
    {
        var declaringFullName = called.DeclaringType?.FullName;
        var methodName = called.Name?.String;

        if (declaringFullName == "System.Reflection.Assembly" &&
            methodName is "GetCallingAssembly" or "GetExecutingAssembly")
            return true;

        if (declaringFullName == "System.Reflection.MethodBase" &&
            methodName == "GetCurrentMethod")
            return true;

        return declaringFullName is "System.Diagnostics.StackFrame" or "System.Diagnostics.StackTrace";
    }

    /// <summary>
    /// A nested type's <c>TypeRef</c> stores an empty namespace. The namespace lives on the
    /// enclosing type, so <c>YieldAwaitable/YieldAwaiter</c> is still a compiler type.
    /// </summary>
    private static bool IsCompilerOrInterop(ITypeDefOrRef? type)
    {
        for (var depth = 0; type != null && depth < 16; depth++, type = Enclosing(type))
        {
            var ns = type.Namespace ?? "";
            if (ns.StartsWith("System.Runtime.CompilerServices", StringComparison.Ordinal) ||
                ns.StartsWith("System.Runtime.InteropServices", StringComparison.Ordinal))
                return true;

            var name = type.Name?.String ?? "";
            if (name is "RuntimeHelpers" or "Unsafe" or "Interlocked" or "Volatile" or "GCHandle" or "Buffer")
                return true;

            if (ns == "System.Diagnostics" && name is "StackFrame" or "StackTrace")
                return true;
        }

        return false;
    }

    private static ITypeDefOrRef? Enclosing(ITypeDefOrRef type) => type switch
    {
        TypeDef defined => defined.DeclaringType,
        TypeRef reference => reference.DeclaringType,
        TypeSpec spec when spec.ScopeType is { } scope && !ReferenceEquals(scope, spec) => scope,
        _ => null
    };

    /// <summary>
    /// The convention byte also carries HasThis/Generic flags (an instance vararg method is
    /// <c>VarArg | HasThis</c>), so compare the masked convention.
    /// </summary>
    private static bool IsVarArg(MethodBaseSig sig) =>
        (sig.CallingConvention & CallingConvention.Mask) == CallingConvention.VarArg;

    private static bool IsPointerLike(TypeSig? sig) =>
        sig?.ElementType is ElementType.Ptr or ElementType.FnPtr or ElementType.ByRef;

    private static bool HasOpenGeneric(IMethod called)
    {
        if (called is MethodSpec || called.MethodSig.GenParamCount > 0)
            return true;
        if (called.DeclaringType is TypeSpec)
            return true;
        return ContainsGeneric(called.MethodSig.RetType) ||
               called.MethodSig.Params.Any(ContainsGeneric);
    }

    private static bool ContainsGeneric(TypeSig? sig)
    {
        while (sig != null)
        {
            if (sig.ElementType is ElementType.Var or ElementType.MVar)
                return true;
            if (sig is GenericInstSig)
                return true;
            sig = sig.Next;
        }
        return false;
    }

    private static List<TypeSig>? TryBuildRealParamTypes(
        IMethod target,
        bool isNewobj,
        ReceiverIndex receivers)
    {
        var sig = target.MethodSig;
        if (sig == null || target.DeclaringType == null)
            return null;

        var paramTypes = new List<TypeSig>(sig.Params.Count + (sig.HasThis && !isNewobj ? 1 : 0));
        if (sig.HasThis && !isNewobj)
        {
            var kind = receivers.KindOf(target.DeclaringType);
            if (kind != ReceiverKind.Reference && kind != ReceiverKind.ValueType)
                return null;
            paramTypes.Add(ReceiverParameter(target.DeclaringType, kind));
        }

        paramTypes.AddRange(sig.Params);
        return paramTypes;
    }

    private static MethodDef? CreateProxy(
        IMethod target,
        bool virt,
        string methodName,
        ReceiverIndex receivers,
        ModuleDef module,
        ModuleProxyBucket? bucket,
        bool usePointerTable,
        ProxyLayout layout,
        IList<TypeSig> realParamTypes,
        out int? dummyFoldKey)
    {
        dummyFoldKey = null;
        var sig = target.MethodSig;
        if (sig == null || target.DeclaringType == null)
            return null;

        if (sig.HasThis && virt && receivers.KindOf(target.DeclaringType) == ReceiverKind.ValueType)
            return null;

        var useVirtualDispatch = virt && sig.HasThis;
        var emitNullCheck = false;
        if (useVirtualDispatch)
        {
            // ECMA-335 III.4.18 restricts ldvirtftn to virtual methods; for resolved non-virtual
            // instance targets on callvirt sites, emit an explicit null check + non-virtual dispatch instead.
            // Never emit ldvirtftn when the target could not be resolved.
            var resolved = target.ResolveMethodDef();
            if (resolved == null)
                return null;
            if (!resolved.IsVirtual)
            {
                useVirtualDispatch = false;
                emitNullCheck = true;
            }
        }

        var proxyParamTypes = layout.BuildProxyParamTypes(realParamTypes, module);
        var proxySig = MethodSig.CreateStatic(sig.RetType, proxyParamTypes);
        var proxy = new MethodDefUser(
            methodName,
            proxySig,
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig);

        var body = new CilBody();
        proxy.Body = body;

        if (emitNullCheck)
        {
            var ok = Instruction.Create(OpCodes.Nop);
            var nreType = FrameworkReferences.Type(module, "System", "NullReferenceException");
            var nreCtor = new MemberRefUser(
                module,
                ".ctor",
                MethodSig.CreateInstance(module.CorLibTypes.Void),
                nreType);

            EmitLoadArgument(body, proxy, layout.RealToProxySlot[0]);
            body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, ok));
            body.Instructions.Add(Instruction.Create(OpCodes.Newobj, nreCtor));
            body.Instructions.Add(Instruction.Create(OpCodes.Throw));
            body.Instructions.Add(ok);
        }

        for (var k = 0; k < layout.RealCount; k++)
            EmitLoadArgument(body, proxy, layout.RealToProxySlot[k]);

        if (useVirtualDispatch)
        {
            EmitLoadArgument(body, proxy, layout.RealToProxySlot[0]);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldvirtftn, target));
        }
        else if (bucket != null && usePointerTable)
        {
            EnsurePointerTableFields(bucket, module);
            var indexInstr = Instruction.CreateLdcI4(0);
            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, bucket.FtnField!));
            body.Instructions.Add(indexInstr);

            // AUD-017: Fold dummy arguments into the pointer-table index so dummy parameters are live.
            var foldKey = 0;
            if (layout.DummySlots.Length > 0)
            {
                foldKey = NextCsprngInt32();
                if (foldKey == 0)
                    foldKey = 0x5A3C9E17;
                dummyFoldKey = foldKey;
                foreach (var dummySlot in layout.DummySlots)
                {
                    EmitLoadArgument(body, proxy, dummySlot);
                    body.Instructions.Add(Instruction.Create(OpCodes.Xor));
                }
            }

            body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, bucket.MaskField!));
            body.Instructions.Add(Instruction.Create(OpCodes.Xor));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I));
            bucket.PointerEntries.Add((target, indexInstr, foldKey));
        }
        else
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldftn, target));
        }

        var calliSig = sig.HasThis
            ? MethodSig.CreateInstance(sig.RetType, sig.Params.ToArray())
            : MethodSig.CreateStatic(sig.RetType, sig.Params.ToArray());
        body.Instructions.Add(Instruction.Create(OpCodes.Calli, calliSig));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.KeepOldMaxStack = true;
        body.MaxStack = (ushort)Math.Max(8, proxyParamTypes.Length + 4);
        body.UpdateInstructionOffsets();
        return proxy;
    }

    private static MethodDef? CreateConstructorFactory(
        IMethod ctor,
        string methodName,
        ModuleDef module,
        ProxyLayout layout,
        IList<TypeSig> realParamTypes)
    {
        var sig = ctor.MethodSig;
        if (sig == null || ctor.DeclaringType == null)
            return null;

        var retType = (TypeSig?)module.CorLibTypes.GetCorLibTypeSig(ctor.DeclaringType) ?? new ClassSig(ctor.DeclaringType);
        var proxyParamTypes = layout.BuildProxyParamTypes(realParamTypes, module);
        var factorySig = MethodSig.CreateStatic(retType, proxyParamTypes);
        var factory = new MethodDefUser(
            methodName,
            factorySig,
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig);

        var body = new CilBody();
        factory.Body = body;

        for (var k = 0; k < layout.RealCount; k++)
            EmitLoadArgument(body, factory, layout.RealToProxySlot[k]);
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, ctor));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.KeepOldMaxStack = true;
        body.MaxStack = (ushort)Math.Max(8, proxyParamTypes.Length + 2);
        body.UpdateInstructionOffsets();
        return factory;
    }

    // ldarg takes a parameter operand (a uint16 index), not an int32. Ldarg.ToInstruction(int)
    // throws once a trampoline has five or more arguments, which aborts the whole run.
    private static void EmitLoadArgument(CilBody body, MethodDef method, int index)
    {
        var parameter = method.Parameters[index];
        body.Instructions.Add(parameter.Index switch
        {
            0 => Instruction.Create(OpCodes.Ldarg_0),
            1 => Instruction.Create(OpCodes.Ldarg_1),
            2 => Instruction.Create(OpCodes.Ldarg_2),
            3 => Instruction.Create(OpCodes.Ldarg_3),
            <= byte.MaxValue => Instruction.Create(OpCodes.Ldarg_S, parameter),
            _ => Instruction.Create(OpCodes.Ldarg, parameter)
        });
    }

    private static int RewriteCallSite(
        CilBody callerBody,
        int callIndex,
        MethodDef proxy,
        ProxyLayout layout,
        IList<TypeSig> realParamTypes,
        int? dummyFoldKey,
        Dictionary<TypeSig, List<Local>> localPool,
        out int addedDummyArgs)
    {
        var instr = callerBody.Instructions[callIndex];
        addedDummyArgs = layout.DummyCount;

        if (layout.DummyCount == 0 && !layout.NeedsSpillToLocals)
        {
            instr.OpCode = OpCodes.Call;
            instr.Operand = proxy;
            return 0;
        }

        var dummyValues = BuildCallSiteDummyValues(layout.DummyCount, dummyFoldKey);
        var dummyCursor = 0;

        var replacement = new List<Instruction>(layout.TotalCount + layout.RealCount + 1);
        if (layout.NeedsSpillToLocals)
        {
            callerBody.InitLocals = true;
            var locals = AcquireLocalsForCallSite(callerBody, realParamTypes, localPool);

            // Stack holds [arg_0, ..., arg_{R-1}] with arg_{R-1} on top; pop in reverse order.
            for (var k = layout.RealCount - 1; k >= 0; k--)
                replacement.Add(Instruction.Create(OpCodes.Stloc, locals[k]));

            for (var s = 0; s < layout.TotalCount; s++)
            {
                var realIdx = layout.ProxyToRealIndex[s];
                replacement.Add(realIdx >= 0
                    ? Instruction.Create(OpCodes.Ldloc, locals[realIdx])
                    : Instruction.CreateLdcI4(dummyValues[dummyCursor++]));
            }
        }
        else
        {
            var startSlot = layout.RealCount == 1 ? 1 : 0;
            for (var s = startSlot; s < layout.TotalCount; s++)
                replacement.Add(Instruction.CreateLdcI4(dummyValues[dummyCursor++]));
        }

        replacement.Add(Instruction.Create(OpCodes.Call, proxy));

        // Overwrite the original call/newobj instruction in place so branches, switches,
        // and exception handler boundaries targeting it point to the first replacement instruction.
        instr.OpCode = replacement[0].OpCode;
        instr.Operand = replacement[0].Operand;
        for (var r = 1; r < replacement.Count; r++)
            callerBody.Instructions.Insert(callIndex + r, replacement[r]);

        return replacement.Count - 1;
    }

    private static int[] BuildCallSiteDummyValues(int dummyCount, int? dummyFoldKey)
    {
        var values = new int[dummyCount];
        if (dummyCount == 0)
            return values;

        if (!dummyFoldKey.HasValue)
        {
            for (var i = 0; i < dummyCount; i++)
                values[i] = NextCsprngInt32();
            return values;
        }

        // Split dummyFoldKey across all dummy arguments via fresh per-call-site XOR shares so
        // every call site pushes distinct constants whose XOR equals dummyFoldKey.
        var acc = 0;
        for (var i = 0; i < dummyCount - 1; i++)
        {
            var share = NextCsprngInt32();
            values[i] = share;
            acc ^= share;
        }
        values[dummyCount - 1] = acc ^ dummyFoldKey.Value;
        return values;
    }

    private static Local[] AcquireLocalsForCallSite(
        CilBody callerBody,
        IList<TypeSig> realParamTypes,
        Dictionary<TypeSig, List<Local>> localPool)
    {
        var usedPerType = new Dictionary<TypeSig, int>(TypeSigEqualityComparer.Instance);
        var result = new Local[realParamTypes.Count];
        for (var k = 0; k < realParamTypes.Count; k++)
        {
            var typeSig = realParamTypes[k];
            var usedIndex = usedPerType.GetValueOrDefault(typeSig);
            usedPerType[typeSig] = usedIndex + 1;

            if (!localPool.TryGetValue(typeSig, out var poolList))
            {
                poolList = new List<Local>();
                localPool[typeSig] = poolList;
            }

            if (usedIndex < poolList.Count)
            {
                result[k] = poolList[usedIndex];
            }
            else
            {
                var local = new Local(typeSig);
                callerBody.Variables.Add(local);
                poolList.Add(local);
                result[k] = local;
            }
        }

        return result;
    }

    private sealed class TypeSigEqualityComparer : IEqualityComparer<TypeSig>
    {
        public static readonly TypeSigEqualityComparer Instance = new();
        private static readonly SigComparer Comparer = new();

        public bool Equals(TypeSig? x, TypeSig? y) => Comparer.Equals(x, y);
        public int GetHashCode(TypeSig obj) => Comparer.GetHashCode(obj);
    }

    private sealed class ProxyLayout
    {
        public int RealCount { get; }
        public int DummyCount { get; }
        public int TotalCount => RealCount + DummyCount;
        public int[] ProxyToRealIndex { get; }
        public int[] RealToProxySlot { get; }
        public int[] DummySlots { get; }
        public bool NeedsSpillToLocals { get; }

        private ProxyLayout(
            int realCount,
            int dummyCount,
            int[] proxyToRealIndex,
            int[] realToProxySlot,
            int[] dummySlots,
            bool needsSpillToLocals)
        {
            RealCount = realCount;
            DummyCount = dummyCount;
            ProxyToRealIndex = proxyToRealIndex;
            RealToProxySlot = realToProxySlot;
            DummySlots = dummySlots;
            NeedsSpillToLocals = needsSpillToLocals;
        }

        public static ProxyLayout Identity(int realCount)
        {
            var proxyToReal = new int[realCount];
            var realToSlot = new int[realCount];
            for (var i = 0; i < realCount; i++)
            {
                proxyToReal[i] = i;
                realToSlot[i] = i;
            }
            return new ProxyLayout(realCount, 0, proxyToReal, realToSlot, Array.Empty<int>(), needsSpillToLocals: false);
        }

        public static ProxyLayout Create(IList<TypeSig> realParamTypes, string seedKey, byte[] buildSalt)
        {
            var realCount = realParamTypes.Count;
            if (realCount == 0 || !IsEligibleForPermutation(realParamTypes))
                return Identity(realCount);

            // AUD-017: Derive per-build CSPRNG layout permutation from buildSalt + proxy key.
            var digest = HMACSHA256.HashData(buildSalt, Encoding.UTF8.GetBytes(seedKey));
            var seed = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(0, 4));
            var rng = new Random(unchecked((int)seed));
            var dummyCount = (digest[4] & 1) == 0 ? 1 : 2;
            var total = realCount + dummyCount;

            var realOrder = new int[realCount];
            for (var i = 0; i < realCount; i++)
                realOrder[i] = i;

            if (realCount >= 2)
            {
                for (var i = realCount - 1; i > 0; i--)
                {
                    var j = rng.Next(i + 1);
                    (realOrder[i], realOrder[j]) = (realOrder[j], realOrder[i]);
                }

                var isIdentity = true;
                for (var i = 0; i < realCount; i++)
                {
                    if (realOrder[i] != i)
                    {
                        isIdentity = false;
                        break;
                    }
                }

                if (isIdentity)
                {
                    var swapWith = realCount == 2 ? 1 : 1 + rng.Next(realCount - 1);
                    (realOrder[0], realOrder[swapWith]) = (realOrder[swapWith], realOrder[0]);
                }
            }

            var slotIndices = new int[total];
            for (var i = 0; i < total; i++)
                slotIndices[i] = i;
            for (var i = total - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (slotIndices[i], slotIndices[j]) = (slotIndices[j], slotIndices[i]);
            }

            var isDummySlot = new bool[total];
            for (var d = 0; d < dummyCount; d++)
                isDummySlot[slotIndices[d]] = true;

            var proxyToReal = new int[total];
            var realToSlot = new int[realCount];
            var dummySlots = new int[dummyCount];
            var realCursor = 0;
            var dummyCursor = 0;
            for (var s = 0; s < total; s++)
            {
                if (isDummySlot[s])
                {
                    proxyToReal[s] = -1;
                    dummySlots[dummyCursor++] = s;
                }
                else
                {
                    var realIdx = realOrder[realCursor++];
                    proxyToReal[s] = realIdx;
                    realToSlot[realIdx] = s;
                }
            }

            // If R == 1 and real arg occupies slot 0, the argument is already at stack bottom.
            var needsSpill = realCount >= 2 || proxyToReal[0] != 0;
            return new ProxyLayout(realCount, dummyCount, proxyToReal, realToSlot, dummySlots, needsSpill);
        }

        public TypeSig[] BuildProxyParamTypes(IList<TypeSig> realParamTypes, ModuleDef module)
        {
            var result = new TypeSig[TotalCount];
            for (var s = 0; s < TotalCount; s++)
            {
                var realIdx = ProxyToRealIndex[s];
                result[s] = realIdx >= 0 ? realParamTypes[realIdx] : module.CorLibTypes.Int32;
            }
            return result;
        }

        private static bool IsEligibleForPermutation(IList<TypeSig> realParamTypes)
        {
            foreach (var paramType in realParamTypes)
            {
                if (ContainsDisallowedSlotType(paramType))
                    return false;
            }
            return true;
        }

        private static bool ContainsDisallowedSlotType(TypeSig? sig, int depth = 0)
        {
            if (sig == null || depth > 32)
                return true;

            switch (sig)
            {
                case ByRefSig:
                case PinnedSig:
                case SentinelSig:
                case GenericVar:
                case GenericMVar:
                    return true;
                case GenericInstSig generic:
                    if (IsByRefLikeType(generic.GenericType?.TypeDefOrRef))
                        return true;
                    foreach (var arg in generic.GenericArguments)
                    {
                        if (ContainsDisallowedSlotType(arg, depth + 1))
                            return true;
                    }
                    return false;
                case ClassOrValueTypeSig classOrValueType:
                    return IsByRefLikeType(classOrValueType.TypeDefOrRef);
                case ArraySig:
                case SZArraySig:
                case PtrSig:
                case CModReqdSig:
                case CModOptSig:
                    return ContainsDisallowedSlotType(sig.Next, depth + 1);
                default:
                    return sig.ElementType is ElementType.TypedByRef
                        or ElementType.ByRef
                        or ElementType.Pinned
                        or ElementType.Sentinel
                        or ElementType.Var
                        or ElementType.MVar;
            }
        }

        private static bool IsByRefLikeType(ITypeDefOrRef? typeRef)
        {
            if (typeRef == null)
                return false;

            var fullName = typeRef.FullName;
            if (fullName is "System.Span`1"
                or "System.ReadOnlySpan`1"
                or "System.ArgIterator"
                or "System.RuntimeArgumentHandle"
                or "System.TypedReference")
            {
                return true;
            }

            var resolved = typeRef.ResolveTypeDef();
            if (resolved == null || !resolved.HasCustomAttributes)
                return false;

            foreach (var attr in resolved.CustomAttributes)
            {
                if (string.Equals(
                        attr.TypeFullName,
                        "System.Runtime.CompilerServices.IsByRefLikeAttribute",
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The receiver the call site already pushed: the value type's address, or the object reference.
    /// A corlib primitive stays a primitive (<c>int32&amp;</c>), not a <c>valuetype</c> token.
    /// </summary>
    private static TypeSig ReceiverParameter(ITypeDefOrRef declaring, ReceiverKind kind)
    {
        if (declaring.Module?.CorLibTypes.GetCorLibTypeSig(declaring) is { } corLib)
            return corLib.IsValueType ? new ByRefSig(corLib) : corLib;

        return kind == ReceiverKind.ValueType
            ? new ByRefSig(new ValueTypeSig(declaring))
            : new ClassSig(declaring);
    }

    private enum ReceiverKind { Unknown, Reference, ValueType }

    /// <summary>
    /// How each type is used in this module. <see cref="TypeRef.IsValueType"/> is false when the
    /// assembly cannot be resolved, and a nested type's namespace is empty, so the signatures
    /// already in the module are the other source: a <c>valuetype</c> encoding is a value type.
    /// </summary>
    private sealed class ReceiverIndex
    {
        private readonly Dictionary<string, ReceiverKind> _kinds = new(StringComparer.Ordinal);

        public static ReceiverIndex Build(ModuleDef module)
        {
            var index = new ReceiverIndex();
            foreach (var member in module.GetMemberRefs())
            {
                if (member.MethodSig != null)
                    index.Note(member.MethodSig);
                else
                    index.Note(member.FieldSig?.Type);
            }

            foreach (var type in module.GetTypes())
            {
                foreach (var field in type.Fields)
                    index.Note(field.FieldSig?.Type);
                foreach (var method in type.Methods)
                {
                    index.Note(method.MethodSig);
                    if (!method.HasBody)
                        continue;
                    foreach (var local in method.Body.Variables)
                        index.Note(local.Type);
                }
            }

            return index;
        }

        public ReceiverKind KindOf(ITypeDefOrRef? type)
        {
            if (type == null)
                return ReceiverKind.Unknown;

            if (type is TypeSpec spec)
                return KindOfSignature(spec.TypeSig);

            if (type.Module?.CorLibTypes.GetCorLibTypeSig(type) is { } corLib)
                return corLib.IsValueType ? ReceiverKind.ValueType : ReceiverKind.Reference;

            if (type is TypeDef defined)
                return defined.IsValueType ? ReceiverKind.ValueType : ReceiverKind.Reference;

            if (type is TypeRef reference)
            {
                var resolved = reference.Resolve();
                if (resolved != null)
                    return resolved.IsValueType ? ReceiverKind.ValueType : ReceiverKind.Reference;
            }

            return _kinds.TryGetValue(Key(type), out var kind) ? kind : ReceiverKind.Unknown;
        }

        private static ReceiverKind KindOfSignature(TypeSig? sig)
        {
            sig = sig?.RemovePinnedAndModifiers();
            if (sig is GenericInstSig generic)
            {
                if (generic.GenericType is ValueTypeSig)
                    return ReceiverKind.ValueType;
                if (generic.GenericType is ClassSig)
                    return ReceiverKind.Reference;
                return ReceiverKind.Unknown;
            }

            if (sig == null)
                return ReceiverKind.Unknown;
            if (sig.IsValueType || sig.ElementType == ElementType.ValueType)
                return ReceiverKind.ValueType;
            if (sig.ElementType is ElementType.Class or ElementType.Object or ElementType.String)
                return ReceiverKind.Reference;
            return ReceiverKind.Unknown;
        }

        private void Note(MethodBaseSig? sig)
        {
            if (sig == null)
                return;
            Note(sig.RetType);
            foreach (var parameter in sig.Params)
                Note(parameter);
            if (sig.ParamsAfterSentinel == null)
                return;
            foreach (var parameter in sig.ParamsAfterSentinel)
                Note(parameter);
        }

        private void Note(TypeSig? sig)
        {
            for (var depth = 0; sig != null && depth < 32; depth++)
            {
                sig = sig.RemovePinnedAndModifiers();
                switch (sig)
                {
                    case null:
                        return;
                    case GenericInstSig generic:
                        Note(generic.GenericType);
                        foreach (var argument in generic.GenericArguments)
                            Note(argument);
                        return;
                    case FnPtrSig function:
                        Note(function.MethodSig);
                        return;
                    case ValueTypeSig valueType:
                        Remember(valueType.TypeDefOrRef, ReceiverKind.ValueType);
                        return;
                    case ClassSig reference:
                        Remember(reference.TypeDefOrRef, ReceiverKind.Reference);
                        return;
                    default:
                        sig = sig.Next;
                        break;
                }
            }
        }

        private void Remember(ITypeDefOrRef? type, ReceiverKind kind)
        {
            if (type == null || type is TypeSpec)
                return;

            var key = Key(type);
            if (_kinds.TryGetValue(key, out var existing) && existing != kind)
            {
                _kinds[key] = ReceiverKind.Unknown;
                return;
            }

            _kinds[key] = kind;
        }

        private static string Key(ITypeDefOrRef type)
        {
            var scope = type.Scope switch
            {
                AssemblyRef assembly => assembly.FullName,
                ModuleRef moduleRef => "module:" + moduleRef.Name.String,
                ModuleDef module when module.Assembly != null => module.Assembly.FullName,
                _ => type.Scope?.ToString() ?? ""
            };
            return scope + "|" + type.FullName;
        }
    }
}
