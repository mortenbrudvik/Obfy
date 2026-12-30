using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using dnlib.DotNet;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Obfy.Core.Virtualization;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Replaces eligible instance, static, generic, and reference-type constructor methods with a
/// stub that calls the imported <c>Obfy.Runtime.Vm.Run</c> interpreter. Supports
/// <c>catch</c>/<c>finally</c>/<c>fault</c>/<c>filter</c> EH, closed &amp; direct open generics,
/// byref, custom structs, <c>Nullable{T}</c>, <c>IntPtr</c>/<c>UIntPtr</c>, reference-type
/// constructors, and a basic-block rolling bytecode keystream. Uses reflection-free static IL
/// dispatchers on <see cref="VmImporter"/> across all runtime profiles (and restricts targets to
/// statically dispatchable members on NativeAOT / Unity IL2CPP / Blazor WASM). Selection, encoding,
/// seed XOR / encrypted pool generation, and import are delegated to <see cref="VmEncoder"/>,
/// <see cref="VmSeed"/>, and <see cref="VmImporter"/>.
/// </summary>
public class VirtualizationObfuscator : IObfuscator
{
    private static readonly IReadOnlyDictionary<MethodDef, int> EmptyIds =
        new Dictionary<MethodDef, int>();

    private readonly ILogger<VirtualizationObfuscator> _logger;

    public VirtualizationObfuscator(ILogger<VirtualizationObfuscator> logger) => _logger = logger;

    public string Name => "Virtualization";
    public int Priority => (int)ObfuscationPhase.Virtualization;
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;
    public bool IsEnabled(ObfySettings settings) => IsActive(settings);

    internal static bool IsActive(ObfySettings settings) =>
        settings.Virtualization.Enabled && RuntimeProfileGating.AllowsManagedVm(settings.RuntimeProfile);

    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var stats = new ObfuscationStatistics();
        var max = context.Settings.Virtualization.MaxMethods;
        if (max is < 1 or > 256)
        {
            return Task.FromResult(ObfuscationResult.Failed(
                $"Virtualization.MaxMethods must be 1-256 (got {max})."));
        }

        var requestedInstances = context.Settings.Virtualization.VmInstances;
        if (requestedInstances is < 1 or > 4)
        {
            return Task.FromResult(ObfuscationResult.Failed(
                $"Virtualization.VmInstances must be 1-4 (got {requestedInstances})."));
        }

        try
        {
            var staticDispatchOnly = context.Settings.RuntimeProfile != RuntimeProfile.Default;
            var plan = GetOrCreateSelectionPlan(context);
            var eligible = 0;
            var overflowNames = new List<string>();
            var offloaded = context.OffloadedNativeMethods;
            foreach (var method in plan.Candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (offloaded.Contains(method))
                    continue;
                if (plan.InitialSelectedSet.Contains(method))
                {
                    eligible++;
                    continue;
                }

                // A fresh table per probe: a shared one fills up across a large assembly's candidates
                // and would then misreport perfectly encodable methods as out of range.
                if (VmEncoder.TryEncode(
                        method, EmptyIds, new VmMemberTables(),
                        out _, out var skipReason,
                        branchOffsetReserve: 0, methodTableReserve: 0, staticDispatchOnly: staticDispatchOnly))
                {
                    eligible++;
                    if (overflowNames.Count < 10)
                        overflowNames.Add(method.FullName);
                    continue;
                }

                if (skipReason is VmSkipReasons.NoBody or VmSkipReasons.Constructor)
                {
                    _logger.LogDebug("Virtualization skipped {Method}: {Reason}", method.FullName, skipReason);
                    continue;
                }

                context.SkippedItems.Add(SkippedItem.UnsupportedMethod(
                    method.FullName, skipReason ?? VmSkipReasons.UnsupportedOpcode));
                _logger.LogDebug("Virtualization skipped {Method}: {Reason}", method.FullName, skipReason);
            }

            if (eligible > max)
            {
                var extra = overflowNames.Count == 0
                    ? string.Empty
                    : " Not virtualized (first 10): " + string.Join(", ", overflowNames) + ".";
                var warning = $"Virtualization: maxMethods={max} reached; further eligible methods were skipped.{extra}";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
            }

            foreach (var (droppedMethod, reason) in plan.DroppedInSelection)
            {
                context.SkippedItems.Add(SkippedItem.UnsupportedMethod(
                    droppedMethod.FullName, reason ?? VmSkipReasons.UnsupportedOpcode));
                _logger.LogDebug("Virtualization dropped a selected method at selection encode: {Reason}", reason);
            }

            var selectedForFinal = offloaded.Count == 0
                ? plan.FinalSelected
                : plan.FinalSelected.Where(m => !offloaded.Contains(m)).ToList();
            if (selectedForFinal.Count == 0)
            {
                const string unused = "Virtualization was enabled but no eligible methods were encoded.";
                context.Warnings.Add(unused);
                _logger.LogWarning("{Warning}", unused);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            var nativeVm = context.Settings.Virtualization.NativeVm &&
                           context.Settings.Packing.Enabled &&
                           context.Settings.Packing.IsNative &&
                           !staticDispatchOnly;

            if (nativeVm && requestedInstances > 1)
            {
                const string nativeMultiVmWarning =
                    "Virtualization: vmInstances > 1 is only supported in managed VM mode; nativeVm uses a single native VM instance.";
                context.Warnings.Add(nativeMultiVmWarning);
                _logger.LogWarning("{Warning}", nativeMultiVmWarning);
            }

            var baseSeed = VmSeed.Compute(context);
            var effectiveInstances = nativeVm ? 1 : Math.Min(requestedInstances, selectedForFinal.Count);
            var buckets = PartitionForInstances(selectedForFinal, effectiveInstances, baseSeed);

            var droppedAtFinal = new List<MethodDef>();
            var totalVirtualized = 0;
            var importedInstances = 0;

            for (var bucketIndex = 0; bucketIndex < buckets.Count; bucketIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bucketMethods = buckets[bucketIndex];
                if (bucketMethods.Count == 0)
                    continue;

                var (encoded, tables) = EncodeFinal(bucketMethods, (method, reason) =>
                {
                    droppedAtFinal.Add(method);
                    context.SkippedItems.Add(SkippedItem.UnsupportedMethod(
                        method.FullName, reason ?? VmSkipReasons.UnsupportedOpcode));
                    _logger.LogDebug("Virtualization dropped a selected method at final encode: {Reason}", reason);
                }, cancellationToken, staticDispatchOnly: staticDispatchOnly);

                if (encoded.Count == 0)
                    continue;

                var blob = Concat(encoded);
                var starts = PrefixSums(encoded);
                var seed = effectiveInstances == 1
                    ? baseSeed
                    : VmSeed.DeriveInstanceSeed(baseSeed, bucketIndex);
                var opMap = VmSeed.CreateOpMap(seed);
                var cloneEncodedByCanonical = VmSeed.CreateCloneEncodedBytes(seed, opMap);
                var xorKey = VmSeed.CreateXorKey(seed);
                var (opMapMask, xorKeyMask, idMask) = VmSeed.CreateMasks(seed);
                var poolKey = VmSeed.CreatePoolKey(seed);
                var poolKeyMask = VmSeed.CreatePoolKeyMask(seed);
                var strPoolBlob = VmSeed.EncryptStringPool(tables.StringPool, poolKey);
                var constPoolBlob = VmSeed.EncryptConstantPool(tables.ConstantPool, poolKey);
                var (ehStarts, ehTable) = VmEncoder.PackEhTables(encoded);
                VmSeed.Apply(blob, starts, opMap, xorKey, cloneEncodedByCanonical, seed, ehStarts, ehTable);

                var localCounts = new byte[encoded.Count];
                var maxStacks = new byte[encoded.Count];
                for (var i = 0; i < encoded.Count; i++)
                {
                    localCounts[i] = encoded[i].LocalCount >= 255 ? (byte)255 : (byte)encoded[i].LocalCount;
                    maxStacks[i] = (byte)encoded[i].MaxStack;
                }

                MethodDef run;
                try
                {
                    // Strip modifiers like the parameters below: init-only setters return void modreq(IsExternalInit),
                    // and a custom modifier does not belong in the ldtoken type signature.
                    // Also replace open generic parameters (!0 / !!0) with System.Object because Vm.<cctor> is non-generic;
                    // WriteStub boxes/unboxes !0/!!0 at the boundary so the VM treats them as opaque reference slots.
                    var returnTypeSigs = encoded
                        .Select(e => NormalizeVmMetadataSig(e.Method.MethodSig.RetType, module))
                        .ToList();
                    var returnTypes = returnTypeSigs
                        .Select(s => s.ToTypeDefOrRef())
                        .ToList();
                    var argumentCounts = new int[encoded.Count];
                    var argumentTypeSigs = new List<TypeSig>();
                    var argumentTypes = new List<ITypeDefOrRef>();
                    for (var i = 0; i < encoded.Count; i++)
                    {
                        var parameters = encoded[i].Method.Parameters;
                        argumentCounts[i] = parameters.Count;
                        foreach (var parameter in parameters)
                        {
                            var signature = NormalizeVmMetadataSig(parameter.Type, module);
                            argumentTypeSigs.Add(signature);
                            argumentTypes.Add(signature.ToTypeDefOrRef());
                        }
                    }

                    var (localKindCounts, localKinds) = VmEncoder.PackLocalKinds(encoded);

                    if (nativeVm)
                    {
                        var nativeOpMap = (byte[])opMap.Clone();
                        for (var c = 0; c < VmSeed.CloneSlotCount; c++)
                        {
                            var canonical = (byte)VmSeed.CloneableOps[c];
                            var wire = cloneEncodedByCanonical[canonical];
                            if (wire != 0)
                                nativeOpMap[wire] = canonical;
                        }

                        var nativeReturnKinds = new byte[encoded.Count];
                        for (var i = 0; i < encoded.Count; i++)
                        {
                            nativeReturnKinds[i] = VmStaticDispatchRules.TryClassifyTypeSig(returnTypeSigs[i], module, out var rk, out _, out _)
                                ? rk
                                : VmStaticDispatchRules.VmKindRef;
                        }

                        var methodSigInfo = new ushort[tables.Methods.Count];
                        for (var i = 0; i < tables.Methods.Count; i++)
                        {
                            var msig = tables.Methods[i].MethodSig;
                            var pcnt = msig?.Params.Count ?? 0;
                            var hasThis = msig?.HasThis == true ? 1 : 0;
                            methodSigInfo[i] = (ushort)((pcnt & 0xFF) | (hasThis << 8));
                        }

                        context.NativeVmPayload = new NativeVmPayload
                        {
                            Code = (byte[])blob.Clone(),
                            Starts = (int[])starts.Clone(),
                            OpMap = nativeOpMap,
                            XorKey = (byte[])xorKey.Clone(),
                            OpMapMask = opMapMask,
                            XorKeyMask = xorKeyMask,
                            IdMask = idMask,
                            LocalCounts = (byte[])localCounts.Clone(),
                            MaxStacks = (byte[])maxStacks.Clone(),
                            ReturnKinds = nativeReturnKinds,
                            ArgumentCounts = (int[])argumentCounts.Clone(),
                            MethodSigInfo = methodSigInfo,
                            EhStarts = (int[])ehStarts.Clone(),
                            EhTable = (int[])ehTable.Clone(),
                            HostFlags = context.Settings.Protection.AntiDebug ? NativePacker.OverlayHeader.FlagAntiDebug : 0u
                        };
                    }

                    var vmType = VmImporter.Import(
                        context, blob, starts, opMap, xorKey,
                        tables.Methods, tables.Fields, tables.Types, returnTypes,
                        argumentTypes, argumentCounts, localCounts, maxStacks,
                        opMapMask, xorKeyMask, idMask, tables.FieldIsStatic, staticDispatchOnly,
                        returnTypeSigs, argumentTypeSigs, tables.MethodCallFlags,
                        strPoolBlob, constPoolBlob, poolKey, poolKeyMask, ehStarts, ehTable, seed,
                        localKindCounts, localKinds, cloneEncodedByCanonical, nativeVm);
                    run = vmType.FindMethod("Run")
                        ?? throw new InvalidOperationException("Virtualization failed: Run missing.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return Task.FromResult(ObfuscationResult.Failed($"Virtualization failed: {ex.Message}", ex));
                }

                for (var i = 0; i < encoded.Count; i++)
                    VmImporter.WriteStub(encoded[i].Method, run, i, idMask, encoded[i].PrologueInstructionCount);

                totalVirtualized += encoded.Count;
                importedInstances++;
            }

            if (droppedAtFinal.Count > 0)
            {
                if (context.ConstantEncryptionFallback is not null)
                    stats.ConstantsEncrypted += context.ConstantEncryptionFallback.EncryptDroppedMethods(droppedAtFinal, cancellationToken);
                if (context.StringEncryptionFallback is not null)
                    stats.StringsEncrypted += context.StringEncryptionFallback.EncryptDroppedMethods(droppedAtFinal, cancellationToken);
            }

            if (totalVirtualized == 0)
            {
                const string none = "Virtualization was enabled but no eligible methods were encoded.";
                context.Warnings.Add(none);
                _logger.LogWarning("{Warning}", none);
                return Task.FromResult(ObfuscationResult.Successful(stats));
            }

            stats.ProtectionsApplied = totalVirtualized;
            _logger.LogInformation("Virtualized {Count} methods across {Instances} VM instance(s)", totalVirtualized, importedInstances);
            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Virtualization failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Virtualization failed: {ex.Message}", ex));
        }
    }

    internal static List<MethodDef> CollectCandidates(ModuleDef module, PipelineContext context)
    {
        var candidates = new List<MethodDef>();
        var attributedOnly = context.Settings.Virtualization.TargetMode == ProtectionTargetMode.AttributedOnly;
        var nativeOffloadSelected = NativeOffloadObfuscator.SelectEligibleSet(context);
        foreach (var type in module.GetTypes())
        {
            if (RuntimeInjection.IsInjectedHelper(context, type) || type.IsGlobalModuleType)
                continue;
            if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.Virtualization, context.Warnings))
                continue;
            foreach (var method in type.Methods)
            {
                if (context.OffloadedNativeMethods.Contains(method) || nativeOffloadSelected.Contains(method))
                    continue;
                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.Virtualization, context.Warnings))
                    continue;
                if (attributedOnly && !ObfuscationAttributeRules.HasExplicitInclude(method, ObfuscationFeature.Virtualization, context.Settings))
                    continue;
                candidates.Add(method);
            }
        }

        return candidates;
    }

    internal static HashSet<MethodDef> SelectSet(PipelineContext context)
    {
        if (!IsActive(context.Settings) || context.Settings.Virtualization.MaxMethods is < 1 or > 256)
            return new HashSet<MethodDef>();

        return GetOrCreateSelectionPlan(context).FinalSelectedSet;
    }

    internal static VmSelectionPlan GetOrCreateSelectionPlan(PipelineContext context)
    {
        var max = context.Settings.Virtualization.MaxMethods;
        var staticDispatchOnly = context.Settings.RuntimeProfile != RuntimeProfile.Default;
        if (context.VmSelectionPlan is { } cached &&
            cached.MaxMethods == max &&
            cached.StaticDispatchOnly == staticDispatchOnly)
        {
            return cached;
        }

        var module = context.RequireModule();
        var candidates = CollectCandidates(module, context);

        var settings = context.Settings;
        var hasAntiDebug = context.InjectedHelperMap.Keys.Any(t => t.Name == "<AntiDebug>");
        var hasAntiTamper = context.AntiTamperMetadata is not null ||
                            context.InjectedHelperMap.Keys.Any(t => t.Name == "<AntiTamper>");
        var hasResourceDecryptor = context.InjectedHelperMap.Keys.Any(t => t.Name == "<ResourceDecryptor>");

        var pendingAntiDebug = settings.Protection.AntiDebug && !hasAntiDebug;
        var pendingAntiTamperEntry = settings.Protection.AntiTamper.Enabled &&
                                     RuntimeProfileGating.AllowsAntiTamper(settings.RuntimeProfile) &&
                                     settings.Protection.AntiTamper.CheckEntryPoint &&
                                     !hasAntiTamper;
        var pendingResourceEncryption = settings.ResourceEncryption.Enabled && !hasResourceDecryptor;

        var entryPoint = module.EntryPoint;
        int BranchReserveFor(MethodDef method)
        {
            var reserve = 0;
            if (pendingAntiDebug)
                reserve += 3;
            if (pendingAntiTamperEntry && ReferenceEquals(method, entryPoint))
                reserve += 3;
            return reserve;
        }

        var memberReserve = (pendingAntiDebug ? 1 : 0)
                          + (pendingAntiTamperEntry ? 1 : 0)
                          + (pendingResourceEncryption ? 3 : 0);

        var initialSelected = VmEncoder.Select(candidates, max, BranchReserveFor, memberReserve, staticDispatchOnly);
        var droppedInSelection = new List<(MethodDef Method, string? Reason)>();
        var (encoded, _) = EncodeFinal(
            initialSelected,
            (method, reason) => droppedInSelection.Add((method, reason)),
            CancellationToken.None,
            BranchReserveFor,
            memberReserve,
            staticDispatchOnly);
        var finalSelected = encoded.Select(e => e.Method).ToList();

        var plan = new VmSelectionPlan
        {
            MaxMethods = max,
            StaticDispatchOnly = staticDispatchOnly,
            Candidates = candidates,
            InitialSelected = initialSelected,
            InitialSelectedSet = initialSelected.ToHashSet(),
            FinalSelected = finalSelected,
            FinalSelectedSet = finalSelected.ToHashSet(),
            DroppedInSelection = droppedInSelection
        };
        context.VmSelectionPlan = plan;
        return plan;
    }

    internal sealed class VmSelectionPlan
    {
        public required int MaxMethods { get; init; }
        public required bool StaticDispatchOnly { get; init; }
        public required IReadOnlyList<MethodDef> Candidates { get; init; }
        public required IReadOnlyList<MethodDef> InitialSelected { get; init; }
        public required HashSet<MethodDef> InitialSelectedSet { get; init; }
        public required IReadOnlyList<MethodDef> FinalSelected { get; init; }
        public required HashSet<MethodDef> FinalSelectedSet { get; init; }
        public required IReadOnlyList<(MethodDef Method, string? Reason)> DroppedInSelection { get; init; }
    }

    /// <summary>
    /// Encodes the selected methods with their final ids. <see cref="VmEncoder.Select"/> probes
    /// without ids (an intra-VM call is 3 bytes); the real encode uses CallVm (4 bytes), so a method
    /// near a u16 limit can be admitted and then fail. Such a method is dropped and the rest
    /// re-encoded, because their ids and the member tables depend on the final set.
    /// </summary>
    private static (List<EncodedMethod> Encoded, VmMemberTables Tables) EncodeFinal(
        IReadOnlyList<MethodDef> selected,
        Action<MethodDef, string?>? onDropped,
        CancellationToken cancellationToken,
        Func<MethodDef, int>? branchOffsetReserve = null,
        int methodTableReserve = 0,
        bool staticDispatchOnly = false)
    {
        var chosen = selected.ToList();
        while (true)
        {
            var ids = chosen.Select((m, i) => (m, i)).ToDictionary(x => x.m, x => x.i);
            var tables = new VmMemberTables();
            var encoded = new List<EncodedMethod>();
            MethodDef? failed = null;
            foreach (var method in chosen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reserve = branchOffsetReserve?.Invoke(method) ?? 0;
                if (!VmEncoder.TryEncode(
                        method, ids, tables,
                        out var code, out var localCount, out var maxStack, out var ehClauses, out var prologueCount, out var reason,
                        reserve, methodTableReserve, staticDispatchOnly))
                {
                    onDropped?.Invoke(method, reason);
                    failed = method;
                    break;
                }

                encoded.Add(new EncodedMethod(method, code, localCount, maxStack, ehClauses, prologueCount));
            }

            if (failed is null)
                return (encoded, tables);
            chosen.Remove(failed);
        }
    }

    private static TypeSig NormalizeVmMetadataSig(TypeSig sig, ModuleDef module)
    {
        var unwrapped = sig.RemovePinnedAndModifiers() ?? sig;
        if (unwrapped is GenericVar or GenericMVar)
            return module.CorLibTypes.Object;
        if (unwrapped is ByRefSig byRef)
        {
            var inner = byRef.Next?.RemovePinnedAndModifiers() ?? byRef.Next;
            if (inner is GenericVar or GenericMVar)
                return new ByRefSig(module.CorLibTypes.Object);
        }

        if (VmStaticDispatchRules.HasOpenGenericSig(unwrapped))
            return module.CorLibTypes.Object;

        return unwrapped;
    }

    private static byte[] Concat(List<EncodedMethod> encoded)
    {
        var size = 0;
        foreach (var item in encoded)
            size += item.Code.Length;
        var blob = new byte[size];
        var offset = 0;
        foreach (var item in encoded)
        {
            Buffer.BlockCopy(item.Code, 0, blob, offset, item.Code.Length);
            offset += item.Code.Length;
        }

        return blob;
    }

    private static List<List<MethodDef>> PartitionForInstances(
        IReadOnlyList<MethodDef> methods,
        int instanceCount,
        byte[] baseSeed)
    {
        if (instanceCount <= 1)
            return [methods.ToList()];

        var buckets = new List<List<MethodDef>>(instanceCount);
        for (var i = 0; i < instanceCount; i++)
            buckets.Add(new List<MethodDef>());

        // Deterministic seeded shuffle of indices before round-robin assignment so methods from the
        // same declaring type are spread across independent VM ISAs while every bucket stays balanced.
        var order = new int[methods.Count];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;

        var key = HMACSHA256.HashData(baseSeed, Encoding.UTF8.GetBytes("vm-partition"));
        var state = BinaryPrimitives.ReadUInt64LittleEndian(key.AsSpan(0, 8));
        if (state == 0)
            state = 0x9E3779B97F4A7C15UL;

        for (var i = order.Length - 1; i >= 1; i--)
        {
            state ^= state >> 12;
            state ^= state << 25;
            state ^= state >> 27;
            var next = unchecked(state * 0x2545F4914F6CDD1DUL);
            var j = (int)(next % (ulong)(i + 1));
            (order[i], order[j]) = (order[j], order[i]);
        }

        for (var i = 0; i < order.Length; i++)
            buckets[i % instanceCount].Add(methods[order[i]]);

        return buckets;
    }

    private static int[] PrefixSums(List<EncodedMethod> encoded)
    {
        var starts = new int[encoded.Count];
        var offset = 0;
        for (var i = 0; i < encoded.Count; i++)
        {
            starts[i] = offset;
            offset += encoded[i].Code.Length;
        }

        return starts;
    }
}
