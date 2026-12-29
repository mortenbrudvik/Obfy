using System.Diagnostics;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Renames types, methods, fields, and properties to obfuscate symbol names.
/// </summary>
public class SymbolRenamingObfuscator : IObfuscator
{
    /// <summary>
    /// A single assembly had <c>preserveXaml</c> on and no type that looks XAML-bindable.
    /// </summary>
    internal const string NoXamlBindableTypes =
        "preserveXaml is enabled but no ViewModel/View/DependencyObject types were detected. " +
        "Public properties on XAML types may have been renamed. Name view-models *ViewModel / *View, " +
        "or ensure WPF/WinUI assemblies are resolvable.";

    /// <summary>
    /// A closed set had <c>preserveXaml</c> on and no module contained a type that looks XAML-bindable.
    /// Raised once for the set. A library next to a view-model is not, by itself, a missed binding.
    /// </summary>
    internal const string ClosedSetNoXamlBindableTypes =
        "preserveXaml is enabled but no ViewModel/View/DependencyObject types were detected in this closed set. " +
        "Public properties on XAML types may have been renamed. Name view-models *ViewModel / *View, " +
        "or ensure WPF/WinUI assemblies are resolvable.";

    private readonly INameGenerator _nameGenerator;
    private readonly ILogger<SymbolRenamingObfuscator> _logger;

    public SymbolRenamingObfuscator(INameGenerator nameGenerator, ILogger<SymbolRenamingObfuscator> logger)
    {
        _nameGenerator = nameGenerator;
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "SymbolRenaming";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.SymbolRenaming;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.SymbolRenaming.Enabled;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.SymbolRenaming;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting symbol renaming with mode {Mode}", settings.Mode);

        try
        {
            _nameGenerator.Reset();
            ReserveExistingSymbols([module]);

            ObfuscationAttributeRules.WarnIfInclusionsMatchedNothing(
                module, context.Settings, context.Warnings);

            var xamlBindableSeen = 0;
            var virtualGraph = settings.RenameMethods && settings.RenameInternalVirtuals
                ? VirtualSlotGraph.Build([module])
                : null;

            // Collect all renamable symbols first
            var typeRenames = new Dictionary<TypeDef, string>();
            var methodRenames = new Dictionary<MethodDef, string>();
            var fieldRenames = new Dictionary<FieldDef, string>();
            var propertyRenames = new Dictionary<PropertyDef, string>();
            var eventRenames = new Dictionary<EventDef, string>();
            var genericParamRenames = new Dictionary<GenericParam, string>();
            var namespaceRenames = new Dictionary<string, string>(StringComparer.Ordinal);
            var namespaceTargets = new Dictionary<string, List<TypeDef>>(StringComparer.Ordinal);
            var parameterRenameMethods = new List<MethodDef>();
            List<(TypeDef Type, List<MethodDef> Methods)>? overloadMethodCandidates = null;

            var ivtClosure = InternalsVisibleToClosure.Analyze([module]);
            var preserveFriendInternals = settings.PreserveInternalsVisibleTo && ivtClosure.HasExternalFriends(module);
            if (preserveFriendInternals)
            {
                var friends = string.Join(", ", ivtClosure.GetExternalFriends(module));
                context.Warnings.Add(
                    $"InternalsVisibleTo: preserving internal symbols in '{module.Name}' because friend assembly(ies) [{friends}] are outside the obfuscation set. Include them in a closed set or set symbolRenaming.preserveInternalsVisibleTo=false to rename them.");
            }

            var preservedNamespaces = CollectPreservedNamespaces(module, settings, preserveFriendInternals);
            var frameworkPlan = settings.AutoDetectFrameworks
                ? FrameworkAutoExclusionAnalyzer.Analyze([module])
                : FrameworkPreservationPlan.Empty;
            if (frameworkPlan.Summaries.Count > 0)
            {
                context.DetectedFrameworks.AddRange(frameworkPlan.Summaries);
                _logger.LogInformation(
                    "Auto-detected {FrameworkCount} framework(s) for rename-only preservation",
                    frameworkPlan.Summaries.Count);
            }
            var rewritePlan = settings.RewriteXaml
                ? XamlRewritePlan.AnalyzeModule(module, context.Warnings)
                : null;
            var attachedPreservations = settings.RewriteXaml
                ? XamlIlStringSync.CollectAttachedMemberPreservations(module)
                : null;
            if (rewritePlan is not null)
                AddFallbackPreservedNamespaces(module, rewritePlan, preservedNamespaces);
            var useXamlNames = settings.RewriteXaml && HasXamlContent([module]);
            var xamlReferencedTypes = settings.PreserveXaml || settings.RewriteXaml
                ? XamlAssemblyInspector.CollectReferencedTypes(module)
                : null;
            var contextXamlTypes = settings.PreserveXaml ? context.XamlExcludedTypes : null;
            var preservedEnclosingTypes = CollectPreservedEnclosingTypes(
                module,
                context.Settings.Exclusions,
                xamlReferencedTypes,
                closedSetBamlTypes: null,
                contextXamlTypes,
                rewritePlan,
                frameworkPlan);
            if (rewritePlan is not null && settings.RenameNamespaces)
            {
                AddPartiallyExcludedXamlNamespaces(
                    module, context.Settings, context, xamlReferencedTypes, closedSetBamlTypes: null,
                    contextXamlTypes, preservedEnclosingTypes, rewritePlan, preservedNamespaces);
            }

            var referencedHelperFields = CollectReferencedFields(module);
            foreach (var type in module.GetTypes())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (settings.PreserveXaml &&
                    !type.IsGlobalModuleType &&
                    RuntimeInjection.ShouldRename(context, type) &&
                    (IsXamlReferencedType(type, xamlReferencedTypes) ||
                     IsXamlReferencedType(type, contextXamlTypes) ||
                     ObfuscatorHelpers.LooksLikeXamlBindable(type)))
                {
                    xamlBindableSeen++;
                }

                if (ShouldSkipType(
                        type,
                        context,
                        context.Settings.Exclusions,
                        context.Settings.Inclusions,
                        context.Warnings))
                {
                    continue;
                }

                var xamlPreservation = GetXamlPreservation(
                    type,
                    xamlReferencedTypes,
                    closedSetBamlTypes: null,
                    contextXamlTypes,
                    rewritePlan);
                var isRenamableInjectedHelper = IsRenamableInjectedHelper(context, type);
                var effectiveInclusions = isRenamableInjectedHelper
                    ? EmptyInclusions
                    : context.Settings.Inclusions;
                var effectivePreserveFriendInternals = !isRenamableInjectedHelper && preserveFriendInternals;
                var canRenameType = CanRenameType(type, settings, effectiveInclusions, preservedEnclosingTypes, xamlPreservation, frameworkPlan, effectivePreserveFriendInternals);

                if (isRenamableInjectedHelper && !type.IsEnum)
                    StripUnusedLiteralFields(type, referencedHelperFields);

                // Rename type
                if (settings.RenameTypes && canRenameType)
                {
                    var newName = GenerateName(type.Name, settings.Mode, useXamlNames);
                    typeRenames[type] = newName;
                    context.SymbolMap[$"Type:{type.FullName}"] = newName;
                }

                // Collect methods for method and/or parameter renaming while original names still apply
                if (settings.RenameMethods || settings.RenameParameters)
                {
                    List<MethodDef>? typeOverloadCandidates = null;
                    foreach (var method in type.Methods)
                    {
                        if (!CanRenameMethod(method, settings, context.Settings.Exclusions, effectiveInclusions, context.Warnings, xamlPreservation, virtualGraph, context.Settings.RuntimeProfile, rewritePlan, attachedPreservations, frameworkPlan, effectivePreserveFriendInternals))
                            continue;

                        if (settings.RenameMethods)
                        {
                            if (settings.OverloadInduction)
                            {
                                typeOverloadCandidates ??= new List<MethodDef>();
                                typeOverloadCandidates.Add(method);
                            }
                            else
                            {
                                var newName = GenerateName(method.Name, settings.Mode, useXamlNames);
                                methodRenames[method] = newName;
                                context.SymbolMap[MethodSymbolKey(type, method)] = newName;
                            }
                        }

                        if (settings.RenameParameters)
                            parameterRenameMethods.Add(method);
                    }

                    if (typeOverloadCandidates is { Count: > 0 })
                    {
                        overloadMethodCandidates ??= new List<(TypeDef, List<MethodDef>)>();
                        overloadMethodCandidates.Add((type, typeOverloadCandidates));
                    }
                }

                CollectGenericParameterRenames(
                    type,
                    settings,
                    context.Settings.Exclusions,
                    effectiveInclusions,
                    preservedEnclosingTypes,
                    xamlPreservation,
                    xamlReferencedTypes,
                    closedSetBamlTypes: null,
                    contextXamlTypes,
                    context.Warnings,
                    genericParamRenames,
                    context.Settings.RuntimeProfile,
                    rewritePlan,
                    useXamlNames,
                    effectivePreserveFriendInternals);

                // Rename fields
                if (settings.RenameFields)
                {
                    foreach (var field in type.Fields)
                    {
                        if (CanRenameField(field, settings, context.Settings.Exclusions, effectiveInclusions, context.Warnings, xamlPreservation, context.Settings.RuntimeProfile, rewritePlan, attachedPreservations, isRenamableInjectedHelper, frameworkPlan, effectivePreserveFriendInternals))
                        {
                            var newName = GenerateName(field.Name, settings.Mode, useXamlNames);
                            fieldRenames[field] = newName;
                            context.SymbolMap[$"Field:{type.FullName}.{field.Name}"] = newName;
                        }
                    }
                }

                if (settings.RenameProperties)
                {
                    CollectPropertyRenames(
                        type, settings, context.Settings.Exclusions, effectiveInclusions,
                        context, propertyRenames, methodRenames, xamlPreservation, rewritePlan, useXamlNames, frameworkPlan, effectivePreserveFriendInternals);
                }

                if (settings.RenameEvents)
                {
                    CollectEventRenames(
                        type, settings, context.Settings.Exclusions, effectiveInclusions,
                        context, eventRenames, methodRenames, xamlPreservation, rewritePlan, useXamlNames, frameworkPlan, effectivePreserveFriendInternals);
                }

                if (settings.RenameNamespaces &&
                    canRenameType &&
                    !string.IsNullOrEmpty(type.Namespace) &&
                    !ObfuscatorHelpers.IsPinnedAttributeType(type))
                {
                    var originalNs = type.Namespace.String;
                    if (!preservedNamespaces.Contains(originalNs))
                    {
                        if (!namespaceTargets.TryGetValue(originalNs, out var targets))
                        {
                            targets = new List<TypeDef>();
                            namespaceTargets[originalNs] = targets;
                        }

                        targets.Add(type);
                        if (!namespaceRenames.ContainsKey(originalNs))
                        {
                            namespaceRenames[originalNs] = useXamlNames
                                ? _nameGenerator.GenerateNamespaceForXaml(settings.Mode)
                                : _nameGenerator.Generate(originalNs, settings.Mode);
                        }
                    }
                }
            }

            if (virtualGraph is not null)
            {
                AssignInternalVirtualMethodNames(
                    [
                        new VirtualRenameScope(
                            module,
                            context.Settings,
                            context,
                            methodRenames,
                            parameterRenameMethods,
                            xamlReferencedTypes,
                            ClosedSetBamlTypes: null,
                            contextXamlTypes,
                            rewritePlan,
                            useXamlNames,
                            frameworkPlan,
                            preserveFriendInternals)
                    ],
                    virtualGraph);
            }

            if (overloadMethodCandidates is { Count: > 0 })
            {
                AssignOverloadInductionMethodNames(
                    [
                        new ModuleRenameScope(
                            module,
                            settings.Mode,
                            context,
                            typeRenames,
                            methodRenames,
                            fieldRenames,
                            propertyRenames,
                            eventRenames,
                            overloadMethodCandidates,
                            useXamlNames)
                    ]);
            }

            var runtimeNames = SnapshotRuntimeNames(module);
            var xamlSnapshot = rewritePlan is not null ? SnapshotXamlMetadata([module]) : null;

            // A member of a generic instantiation of one of this module's own types (Box<int>.Item) is not
            // referenced through its definition but through a MemberRef the CLR binds by name and signature,
            // and a named argument of a custom attribute ([Info(Note = "x")]) is stored as the member's name,
            // so every such reference has to follow the rename. Resolve them while the original names still
            // match; the definitions are renamed next. The module is the whole set, so nothing is resolved
            // through the assembly resolver.
            var referenceUpdates = new ReferenceUpdates();
            if (typeRenames.Count + methodRenames.Count + fieldRenames.Count + propertyRenames.Count
                + eventRenames.Count + namespaceRenames.Count > 0)
            {
                SnapshotReferences(
                    module, new[] { module }, referenceUpdates, context.Warnings, resolveOutsideSet: false);
            }

            // Apply renames
            foreach (var (type, newName) in typeRenames)
            {
                type.Name = newName;
                stats.TypesRenamed++;
            }

            foreach (var (method, newName) in methodRenames)
            {
                method.Name = newName;
                stats.MethodsRenamed++;
            }

            foreach (var (gp, newName) in genericParamRenames)
                gp.Name = newName;

            foreach (var (field, newName) in fieldRenames)
            {
                field.Name = newName;
                stats.FieldsRenamed++;
            }

            foreach (var (property, newName) in propertyRenames)
            {
                SyncDefaultMember(property, newName);
                property.Name = newName;
                stats.PropertiesRenamed++;
            }

            foreach (var (evt, newName) in eventRenames)
            {
                evt.Name = newName;
                stats.EventsRenamed++;
            }

            foreach (var (originalNs, targets) in namespaceTargets)
            {
                if (targets.Count == 0)
                    continue;

                var newNs = namespaceRenames[originalNs];
                foreach (var type in targets)
                    type.Namespace = newNs;

                context.SymbolMap[$"Namespace:{originalNs}"] = newNs;
                stats.NamespacesRenamed++;
            }

            ApplyReferenceUpdates(referenceUpdates);

            if (rewritePlan is not null && xamlSnapshot is not null)
            {
                PopulateXamlRenameMap(
                    module,
                    namespaceTargets,
                    namespaceRenames,
                    methodRenames,
                    fieldRenames,
                    propertyRenames,
                    eventRenames,
                    xamlSnapshot);
                ApplyXamlRewrites(module, context, xamlSnapshot, rewritePlan);
            }

            RenameDerivedResources(module, runtimeNames, context);

            // Rename parameters using the eligibility captured prior to symbol name mutations
            if (settings.RenameParameters)
                RenameCollectedParameters(parameterRenameMethods, settings, stats, useXamlNames, cancellationToken);

            if (settings.PreserveXaml && !settings.RewriteXaml && xamlBindableSeen == 0)
                context.Warnings.Add(NoXamlBindableTypes);

            _logger.LogInformation(
                "Renamed {Types} types, {Methods} methods, {Fields} fields, {Properties} properties, {Parameters} parameters, {Events} events, {Namespaces} namespaces",
                stats.TypesRenamed, stats.MethodsRenamed, stats.FieldsRenamed,
                stats.PropertiesRenamed, stats.ParametersRenamed, stats.EventsRenamed, stats.NamespacesRenamed);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Symbol renaming failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Symbol renaming failed: {ex.Message}", ex));
        }
    }

    /// <summary>
    /// Compatibility overload that routes a single shared context to all modules. Prefer
    /// <see cref="RenameClosedSet(IReadOnlyList{ValueTuple{ModuleDef, ObfySettings, PipelineContext}}, CancellationToken)"/>
    /// so injected runtime helpers, warnings, statistics, symbol maps, and timings are attributed per module.
    /// </summary>
    public void RenameClosedSet(
        IReadOnlyList<(ModuleDef Module, ObfySettings Settings)> modules,
        PipelineContext sharedContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(sharedContext);

        RenameClosedSet(
            modules.Select(m => (m.Module, m.Settings, sharedContext)).ToList(),
            cancellationToken);
    }

    /// <summary>
    /// Renames symbols across a closed set with a single name-generator reset, then copies
    /// renamed def names (and type namespaces) onto in-set <see cref="TypeRef"/>,
    /// <see cref="MemberRef"/>, and <see cref="ExportedType"/> rows that resolved to those defs.
    /// Each module supplies its own <see cref="PipelineContext"/> so injected helper policies,
    /// statistics, symbol maps, warnings, and processing times are attributed per module.
    /// MemberRefs used from generic instantiations must be the instances CIL/MethodSpec hold;
    /// see <see cref="EnumerateMemberRefs"/>. A single module gets the same treatment for the
    /// references it holds to its own definitions (<see cref="ObfuscateAsync"/>).
    /// </summary>
    public void RenameClosedSet(
        IReadOnlyList<(ModuleDef Module, ObfySettings Settings, PipelineContext Context)> modules,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _logger.LogDebug("Starting closed-set symbol renaming for {Count} modules", modules.Count);

        if (modules.Count == 0)
            return;

        _nameGenerator.Reset();
        ReserveExistingSymbols(modules.Select(static m => m.Module));

        var namespaceRenames = new Dictionary<string, string>(StringComparer.Ordinal);
        var plans = new List<(ModuleDef Module, ObfySettings Settings, PipelineContext Context, ClosedSetRenamePlan Plan)>(modules.Count);

        var anyPreserveXaml = false;
        var anyRewriteXaml = false;
        var anyRenameInternalVirtuals = false;
        HashSet<string>? closedSetBamlTypes = null;
        foreach (var (module, settings, _) in modules)
        {
            if (settings.SymbolRenaming.Enabled &&
                settings.SymbolRenaming.RenameMethods &&
                settings.SymbolRenaming.RenameInternalVirtuals)
            {
                anyRenameInternalVirtuals = true;
            }

            if (settings.SymbolRenaming.Enabled && settings.SymbolRenaming.RewriteXaml)
                anyRewriteXaml = true;

            if (!settings.SymbolRenaming.PreserveXaml && !settings.SymbolRenaming.RewriteXaml)
                continue;

            if (settings.SymbolRenaming.PreserveXaml)
                anyPreserveXaml = true;

            var bamlTypes = XamlAssemblyInspector.CollectBamlReferencedTypes(module);
            if (bamlTypes.Count > 0)
            {
                closedSetBamlTypes ??= new HashSet<string>(StringComparer.Ordinal);
                closedSetBamlTypes.UnionWith(bamlTypes);
            }
        }

        var allModules = modules.Select(static m => m.Module).ToList();
        var rewriteWarnings = anyRewriteXaml ? new List<string>() : null;
        var rewritePlan = anyRewriteXaml
            ? XamlRewritePlan.AnalyzeClosedSet(allModules, rewriteWarnings)
            : null;
        var attachedPreservations = anyRewriteXaml
            ? XamlIlStringSync.CollectAttachedMemberPreservations(allModules)
            : null;
        var useXamlNames = anyRewriteXaml && HasXamlContent(allModules);

        if (rewriteWarnings is { Count: > 0 })
        {
            var firstRewriteModule = modules.FirstOrDefault(static m => m.Settings.SymbolRenaming.Enabled && m.Settings.SymbolRenaming.RewriteXaml);
            if (firstRewriteModule.Context is not null)
            {
                foreach (var w in rewriteWarnings)
                    firstRewriteModule.Context.Warnings.Add(w);
            }
        }

        var virtualGraph = anyRenameInternalVirtuals
            ? VirtualSlotGraph.Build(allModules)
            : null;
        var anyAutoDetectFrameworks = modules.Any(static m =>
            m.Settings.SymbolRenaming.Enabled && m.Settings.SymbolRenaming.AutoDetectFrameworks);
        var closedSetFrameworkPlan = anyAutoDetectFrameworks
            ? FrameworkAutoExclusionAnalyzer.Analyze(allModules)
            : FrameworkPreservationPlan.Empty;
        var closedSetIvtClosure = InternalsVisibleToClosure.Analyze(allModules);
        if (closedSetFrameworkPlan.Summaries.Count > 0)
        {
            var firstAuto = modules.FirstOrDefault(static m =>
                m.Settings.SymbolRenaming.Enabled && m.Settings.SymbolRenaming.AutoDetectFrameworks);
            firstAuto.Context?.DetectedFrameworks.AddRange(closedSetFrameworkPlan.Summaries);
        }

        foreach (var (module, settings, moduleContext) in modules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = new ClosedSetRenamePlan();
            plans.Add((module, settings, moduleContext, plan));

            if (!settings.SymbolRenaming.Enabled)
                continue;

            var moduleRewritePlan = settings.SymbolRenaming.RewriteXaml ? rewritePlan : null;
            var moduleFrameworkPlan = settings.SymbolRenaming.AutoDetectFrameworks
                ? closedSetFrameworkPlan
                : FrameworkPreservationPlan.Empty;
            var modulePreserveFriendInternals =
                settings.SymbolRenaming.PreserveInternalsVisibleTo &&
                closedSetIvtClosure.HasExternalFriends(module);
            if (modulePreserveFriendInternals)
            {
                var friends = string.Join(", ", closedSetIvtClosure.GetExternalFriends(module));
                moduleContext.Warnings.Add(
                    $"InternalsVisibleTo: preserving internal symbols in '{module.Name}' because friend assembly(ies) [{friends}] are outside the closed set. Include them in the closed set or set symbolRenaming.preserveInternalsVisibleTo=false to rename them.");
            }
            plan.Stopwatch.Start();
            ObfuscationAttributeRules.WarnIfInclusionsMatchedNothing(
                module, settings, moduleContext.Warnings);
            CollectClosedSetRenames(
                module, settings, moduleContext, plan, namespaceRenames, closedSetBamlTypes, anyPreserveXaml, virtualGraph, moduleRewritePlan, attachedPreservations, useXamlNames, moduleFrameworkPlan, modulePreserveFriendInternals, cancellationToken);
            plan.Stopwatch.Stop();
        }

        // Resolve while original names still match; apply mutates defs that the resolver keys on.
        // Match in-set refs by assembly name + TFM path so two TFMs of the same identity
        // do not steal each other's TypeRefs via the shared AssemblyResolver cache.
        if (virtualGraph is not null)
        {
            var virtualScopes = plans.ConvertAll(p => new VirtualRenameScope(
                p.Module,
                p.Settings,
                p.Context,
                p.Plan.MethodRenames,
                p.Plan.ParameterRenameMethods,
                p.Plan.ModuleXamlTypes,
                closedSetBamlTypes,
                anyPreserveXaml ? p.Context.XamlExcludedTypes : null,
                p.Settings.SymbolRenaming.RewriteXaml ? rewritePlan : null,
                useXamlNames,
                p.Settings.SymbolRenaming.AutoDetectFrameworks ? closedSetFrameworkPlan : FrameworkPreservationPlan.Empty,
                p.Settings.SymbolRenaming.PreserveInternalsVisibleTo && closedSetIvtClosure.HasExternalFriends(p.Module)));
            foreach (var (_, settings, _, plan) in plans)
            {
                if (settings.SymbolRenaming.Enabled)
                    plan.Stopwatch.Start();
            }

            AssignInternalVirtualMethodNames(virtualScopes, virtualGraph);

            foreach (var (_, settings, _, plan) in plans)
            {
                if (settings.SymbolRenaming.Enabled)
                    plan.Stopwatch.Stop();
            }
        }

        if (plans.Any(static p => p.Plan.OverloadMethodCandidates.Count > 0))
        {
            var scopes = plans.ConvertAll(p => new ModuleRenameScope(
                p.Module,
                p.Settings.SymbolRenaming.Mode,
                p.Context,
                p.Plan.TypeRenames,
                p.Plan.MethodRenames,
                p.Plan.FieldRenames,
                p.Plan.PropertyRenames,
                p.Plan.EventRenames,
                p.Plan.OverloadMethodCandidates,
                useXamlNames));
            AssignOverloadInductionMethodNames(scopes);
        }

        var set = plans.ConvertAll(static p => p.Module);
        var xamlSnapshot = rewritePlan is not null ? SnapshotXamlMetadata(set) : null;
        foreach (var (module, _, moduleContext, plan) in plans)
        {
            plan.Stopwatch.Start();
            SnapshotReferences(module, set, plan.ReferenceUpdates, moduleContext.Warnings, resolveOutsideSet: true);
            plan.Stopwatch.Stop();
        }

        foreach (var (module, settings, moduleContext, plan) in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!settings.SymbolRenaming.Enabled)
                continue;

            plan.Stopwatch.Start();
            var runtimeNames = SnapshotRuntimeNames(module);
            ApplyClosedSetRenames(plan, namespaceRenames, moduleContext, plan.Statistics);
            RenameDerivedResources(module, runtimeNames, moduleContext);

            if (settings.SymbolRenaming.RenameParameters)
                RenameCollectedParameters(plan.ParameterRenameMethods, settings.SymbolRenaming, plan.Statistics, useXamlNames, cancellationToken);
            plan.Stopwatch.Stop();
        }

        // One warning for the set, and only when none of the modules that asked for preserveXaml had a
        // bindable type. Per module, the same text was copied onto every output, so an assembly that
        // did have a view-model was warned about the libraries beside it.
        var xamlPlans = plans.FindAll(static p => p.Settings.SymbolRenaming.Enabled && p.Settings.SymbolRenaming.PreserveXaml && !p.Settings.SymbolRenaming.RewriteXaml);
        if (xamlPlans.Count > 0 && xamlPlans.TrueForAll(static p => p.Plan.XamlBindableSeen == 0))
            xamlPlans[0].Context.Warnings.Add(ClosedSetNoXamlBindableTypes);

        var totalStats = new ObfuscationStatistics();
        foreach (var (_, settings, moduleContext, plan) in plans)
        {
            plan.Stopwatch.Start();
            ApplyReferenceUpdates(plan.ReferenceUpdates);
            plan.Stopwatch.Stop();
        }

        if (rewritePlan is not null && xamlSnapshot is not null)
        {
            foreach (var (module, settings, _, plan) in plans)
            {
                if (!settings.SymbolRenaming.Enabled)
                    continue;

                plan.Stopwatch.Start();
                PopulateXamlRenameMap(
                    module,
                    plan.NamespaceTargets,
                    namespaceRenames,
                    plan.MethodRenames,
                    plan.FieldRenames,
                    plan.PropertyRenames,
                    plan.EventRenames,
                    xamlSnapshot);
                plan.Stopwatch.Stop();
            }

            foreach (var (module, settings, moduleContext, plan) in plans)
            {
                if (!settings.SymbolRenaming.Enabled || !settings.SymbolRenaming.RewriteXaml)
                    continue;

                plan.Stopwatch.Start();
                ApplyXamlRewrites(module, moduleContext, xamlSnapshot, rewritePlan);
                plan.Stopwatch.Stop();
            }
        }

        foreach (var (_, settings, moduleContext, plan) in plans)
        {
            if (!settings.SymbolRenaming.Enabled)
                continue;

            moduleContext.Statistics.Merge(plan.Statistics);
            totalStats.Merge(plan.Statistics);
            RecordProcessingTime(moduleContext, Name, plan.Stopwatch.Elapsed, plan.Statistics.TotalTransformations);
        }

        _logger.LogInformation(
            "Closed-set renamed {Types} types, {Methods} methods, {Fields} fields, {Properties} properties, {Parameters} parameters, {Events} events, {Namespaces} namespaces",
            totalStats.TypesRenamed, totalStats.MethodsRenamed, totalStats.FieldsRenamed,
            totalStats.PropertiesRenamed, totalStats.ParametersRenamed, totalStats.EventsRenamed, totalStats.NamespacesRenamed);
    }

    private static void RecordProcessingTime(
        PipelineContext context,
        string obfuscatorName,
        TimeSpan duration,
        int transformationsApplied)
    {
        for (var i = 0; i < context.ProcessingTimes.Count; i++)
        {
            var existing = context.ProcessingTimes[i];
            if (string.Equals(existing.ObfuscatorName, obfuscatorName, StringComparison.Ordinal))
            {
                context.ProcessingTimes[i] = new ProcessingTimeEntry
                {
                    ObfuscatorName = obfuscatorName,
                    Duration = existing.Duration + duration,
                    TransformationsApplied = existing.TransformationsApplied + transformationsApplied
                };
                return;
            }
        }

        context.ProcessingTimes.Add(new ProcessingTimeEntry
        {
            ObfuscatorName = obfuscatorName,
            Duration = duration,
            TransformationsApplied = transformationsApplied
        });
    }

    private void CollectClosedSetRenames(
        ModuleDef module,
        ObfySettings moduleSettings,
        PipelineContext moduleContext,
        ClosedSetRenamePlan plan,
        Dictionary<string, string> namespaceRenames,
        IReadOnlySet<string>? closedSetBamlTypes,
        bool anyPreserveXaml,
        VirtualSlotGraph? virtualGraph,
        XamlRewritePlan? rewritePlan,
        AttachedMemberPreservations? attachedPreservations,
        bool useXamlNames,
        FrameworkPreservationPlan frameworkPlan,
        bool preserveFriendInternals,
        CancellationToken cancellationToken)
    {
        var settings = moduleSettings.SymbolRenaming;
        var preservedNamespaces = CollectPreservedNamespaces(module, settings, preserveFriendInternals);
        if (rewritePlan is not null)
            AddFallbackPreservedNamespaces(module, rewritePlan, preservedNamespaces);
        var moduleXamlTypes = settings.PreserveXaml || settings.RewriteXaml
            ? XamlAssemblyInspector.CollectConnectorTypes(module)
            : null;
        plan.ModuleXamlTypes = moduleXamlTypes;
        var contextXamlTypes = anyPreserveXaml ? moduleContext.XamlExcludedTypes : null;
        var preservedEnclosingTypes = CollectPreservedEnclosingTypes(
            module,
            moduleSettings.Exclusions,
            moduleXamlTypes,
            closedSetBamlTypes,
            contextXamlTypes,
            rewritePlan,
            frameworkPlan);
        if (rewritePlan is not null && settings.RenameNamespaces)
        {
            AddPartiallyExcludedXamlNamespaces(
                module, moduleSettings, moduleContext, moduleXamlTypes, closedSetBamlTypes,
                contextXamlTypes, preservedEnclosingTypes, rewritePlan, preservedNamespaces);
        }

        var referencedHelperFields = CollectReferencedFields(module);
        foreach (var type in module.GetTypes())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (settings.PreserveXaml &&
                !type.IsGlobalModuleType &&
                RuntimeInjection.ShouldRename(moduleContext, type) &&
                (IsXamlReferencedType(type, moduleXamlTypes) ||
                 IsXamlReferencedType(type, closedSetBamlTypes) ||
                 IsXamlReferencedType(type, contextXamlTypes) ||
                 ObfuscatorHelpers.LooksLikeXamlBindable(type)))
            {
                plan.XamlBindableSeen++;
            }

            if (ShouldSkipType(
                    type,
                    moduleContext,
                    moduleSettings.Exclusions,
                    moduleSettings.Inclusions,
                    moduleContext.Warnings))
            {
                continue;
            }

            var xamlPreservation = GetXamlPreservation(
                type,
                moduleXamlTypes,
                closedSetBamlTypes,
                contextXamlTypes,
                rewritePlan);
            var isRenamableInjectedHelper = IsRenamableInjectedHelper(moduleContext, type);
            var effectiveInclusions = isRenamableInjectedHelper
                ? EmptyInclusions
                : moduleSettings.Inclusions;
            var effectivePreserveFriendInternals = !isRenamableInjectedHelper && preserveFriendInternals;
            var canRenameType = CanRenameType(type, settings, effectiveInclusions, preservedEnclosingTypes, xamlPreservation, frameworkPlan, effectivePreserveFriendInternals);

            if (settings.RenameTypes && canRenameType)
            {
                var newName = GenerateName(type.Name, settings.Mode, useXamlNames);
                plan.TypeRenames[type] = newName;
                moduleContext.SymbolMap[$"Type:{type.FullName}"] = newName;
            }

            if (settings.RenameMethods || settings.RenameParameters)
            {
                List<MethodDef>? typeOverloadCandidates = null;
                foreach (var method in type.Methods)
                {
                    if (!CanRenameMethod(method, settings, moduleSettings.Exclusions, effectiveInclusions, moduleContext.Warnings, xamlPreservation, virtualGraph, moduleSettings.RuntimeProfile, rewritePlan, attachedPreservations, frameworkPlan, effectivePreserveFriendInternals))
                        continue;

                    if (settings.RenameMethods)
                    {
                        if (settings.OverloadInduction)
                        {
                            typeOverloadCandidates ??= new List<MethodDef>();
                            typeOverloadCandidates.Add(method);
                        }
                        else
                        {
                            var newName = GenerateName(method.Name, settings.Mode, useXamlNames);
                            plan.MethodRenames[method] = newName;
                            moduleContext.SymbolMap[MethodSymbolKey(type, method)] = newName;
                        }
                    }

                    if (settings.RenameParameters)
                        plan.ParameterRenameMethods.Add(method);
                }

                if (typeOverloadCandidates is { Count: > 0 })
                    plan.OverloadMethodCandidates.Add((type, typeOverloadCandidates));
            }

            CollectGenericParameterRenames(
                type,
                settings,
                moduleSettings.Exclusions,
                effectiveInclusions,
                preservedEnclosingTypes,
                xamlPreservation,
                moduleXamlTypes,
                closedSetBamlTypes,
                contextXamlTypes,
                moduleContext.Warnings,
                plan.GenericParamRenames,
                moduleSettings.RuntimeProfile,
                rewritePlan,
                useXamlNames,
                effectivePreserveFriendInternals);

            if (isRenamableInjectedHelper && !type.IsEnum)
                StripUnusedLiteralFields(type, referencedHelperFields);

            if (settings.RenameFields)
            {
                foreach (var field in type.Fields)
                {
                    if (CanRenameField(field, settings, moduleSettings.Exclusions, effectiveInclusions, moduleContext.Warnings, xamlPreservation, moduleSettings.RuntimeProfile, rewritePlan, attachedPreservations, isRenamableInjectedHelper, frameworkPlan, effectivePreserveFriendInternals))
                    {
                        var newName = GenerateName(field.Name, settings.Mode, useXamlNames);
                        plan.FieldRenames[field] = newName;
                        moduleContext.SymbolMap[$"Field:{type.FullName}.{field.Name}"] = newName;
                    }
                }
            }

            if (settings.RenameProperties)
            {
                CollectPropertyRenames(
                    type, settings, moduleSettings.Exclusions, effectiveInclusions,
                    moduleContext, plan.PropertyRenames, plan.MethodRenames, xamlPreservation, rewritePlan, useXamlNames, frameworkPlan, effectivePreserveFriendInternals);
            }

            if (settings.RenameEvents)
            {
                CollectEventRenames(
                    type, settings, moduleSettings.Exclusions, effectiveInclusions,
                    moduleContext, plan.EventRenames, plan.MethodRenames, xamlPreservation, rewritePlan, useXamlNames, frameworkPlan, effectivePreserveFriendInternals);
            }

            if (settings.RenameNamespaces &&
                canRenameType &&
                !string.IsNullOrEmpty(type.Namespace) &&
                !ObfuscatorHelpers.IsPinnedAttributeType(type))
            {
                var originalNs = type.Namespace.String;
                if (!preservedNamespaces.Contains(originalNs))
                {
                    if (!plan.NamespaceTargets.TryGetValue(originalNs, out var targets))
                    {
                        targets = new List<TypeDef>();
                        plan.NamespaceTargets[originalNs] = targets;
                    }

                    targets.Add(type);
                    if (!namespaceRenames.ContainsKey(originalNs))
                    {
                        namespaceRenames[originalNs] = useXamlNames
                            ? _nameGenerator.GenerateNamespaceForXaml(settings.Mode)
                            : _nameGenerator.Generate(originalNs, settings.Mode);
                    }
                }
            }
        }
    }

    private static void ApplyClosedSetRenames(
        ClosedSetRenamePlan plan,
        Dictionary<string, string> namespaceRenames,
        PipelineContext moduleContext,
        ObfuscationStatistics stats)
    {
        foreach (var (type, newName) in plan.TypeRenames)
        {
            type.Name = newName;
            stats.TypesRenamed++;
        }

        foreach (var (method, newName) in plan.MethodRenames)
        {
            method.Name = newName;
            stats.MethodsRenamed++;
        }

        foreach (var (gp, newName) in plan.GenericParamRenames)
            gp.Name = newName;

        foreach (var (field, newName) in plan.FieldRenames)
        {
            field.Name = newName;
            stats.FieldsRenamed++;
        }

        foreach (var (property, newName) in plan.PropertyRenames)
        {
            SyncDefaultMember(property, newName);
            property.Name = newName;
            stats.PropertiesRenamed++;
        }

        foreach (var (evt, newName) in plan.EventRenames)
        {
            evt.Name = newName;
            stats.EventsRenamed++;
        }

        foreach (var (originalNs, targets) in plan.NamespaceTargets)
        {
            if (targets.Count == 0)
                continue;

            var newNs = namespaceRenames[originalNs];
            foreach (var type in targets)
                type.Namespace = newNs;

            moduleContext.SymbolMap[$"Namespace:{originalNs}"] = newNs;
            stats.NamespacesRenamed++;
        }
    }

    private void RenameCollectedParameters(
        IReadOnlyList<MethodDef> methods,
        SymbolRenamingSettings settings,
        ObfuscationStatistics stats,
        bool useXamlNames,
        CancellationToken cancellationToken)
    {
        foreach (var method in methods)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var param in method.Parameters)
            {
                if (!string.IsNullOrEmpty(param.Name) && !param.IsHiddenThisParameter)
                {
                    param.Name = GenerateName(param.Name, settings.Mode, useXamlNames);
                    stats.ParametersRenamed++;
                }
            }
        }
    }

    private static HashSet<string> CollectPreservedNamespaces(
        ModuleDef module,
        SymbolRenamingSettings settings,
        bool preserveFriendInternals = false)
    {
        var preserved = new HashSet<string>(StringComparer.Ordinal);
        if (!settings.PreservePublicApi && !preserveFriendInternals)
            return preserved;

        foreach (var type in module.GetTypes())
        {
            if (string.IsNullOrEmpty(type.Namespace))
                continue;
            if ((settings.PreservePublicApi && IsExternallyVisible(type)) ||
                (preserveFriendInternals && InternalsVisibleToClosure.IsFriendVisible(type)))
            {
                preserved.Add(type.Namespace.String);
            }
        }

        return preserved;
    }

    /// <summary>
    /// Pairs every reference of <paramref name="module"/> that points at a definition of <paramref name="set"/>
    /// with that definition, by the names both still carry: type, member and exported-type references, and
    /// the names inside custom attribute blobs (<see cref="SnapshotAttributeBlobs"/>). Nothing is renamed here. With
    /// <paramref name="resolveOutsideSet"/> a reference that names no assembly of the set is also resolved
    /// through the assembly resolver (a type forwarded into the set); a single-module run has no reason to.
    /// </summary>
    private static void SnapshotReferences(
        ModuleDef module,
        IReadOnlyList<ModuleDef> set,
        ReferenceUpdates updates,
        ICollection<string> warnings,
        bool resolveOutsideSet)
    {
        foreach (var typeRef in module.GetTypeRefs())
        {
            var def = FindTypeDefInSet(typeRef, module, set, resolveOutsideSet);
            if (def != null)
                updates.TypeRefs.Add((typeRef, def));
        }

        var seenMemberRefs = new HashSet<MemberRef>(ReferenceEqualityComparer.Instance);
        var unresolvedInSet = 0;
        foreach (var memberRef in EnumerateMemberRefs(module))
        {
            if (!seenMemberRefs.Add(memberRef))
                continue;

            var def = FindMemberDefInSet(memberRef, module, set, resolveOutsideSet);
            if (def != null)
                updates.MemberRefs.Add((memberRef, def));
            else if (IsInSetMemberRef(memberRef, set))
                unresolvedInSet++;
        }

        if (unresolvedInSet > 0)
        {
            warnings.Add(
                $"{unresolvedInSet} MemberRef(s) in {module.Name} resolve to in-set assemblies but were not rewritten.");
        }

        foreach (var exported in module.ExportedTypes)
        {
            var def = FindExportedTypeInSet(exported, module, set, resolveOutsideSet);
            if (def != null)
                updates.ExportedTypes.Add((exported, def));
        }

        SnapshotAttributeBlobs(module, set, updates, warnings, resolveOutsideSet);
    }

    /// <summary>
    /// A custom attribute blob holds two kinds of names. A named argument (<c>[Info(Note = "x")]</c>) is stored as
    /// the NAME of a field or property of the attribute type, which the CLR looks up when the attribute is read:
    /// every named argument whose attribute type is defined in the set is paired with the field or property it
    /// names, found on the attribute type or on a base type in the set (attributes of framework types resolve
    /// to nothing in the set and are left as they are). An enum-typed argument and a <c>typeof</c> argument are
    /// stored as the type's NAME too, and dnlib hands such a type over as a type reference of its own, which
    /// is not a row of the TypeRef table: those references are paired with their definitions like the rows are.
    /// </summary>
    private static void SnapshotAttributeBlobs(
        ModuleDef module,
        IReadOnlyList<ModuleDef> set,
        ReferenceUpdates updates,
        ICollection<string> warnings,
        bool resolveOutsideSet)
    {
        var unparsed = 0;
        foreach (var owner in CustomAttributeOwners(module).Concat(ReferenceCustomAttributeOwners(module)))
        {
            foreach (var attribute in owner.CustomAttributes)
            {
                if (attribute.IsRawBlob)
                {
                    // dnlib could not parse the blob (an enum it cannot resolve), so the names in it stay opaque.
                    if (ResolveTypeInSet(attribute.AttributeType, module, set, resolveOutsideSet) != null)
                        unparsed++;
                    continue;
                }

                AddNamedArguments(attribute.AttributeType, attribute.NamedArguments, module, set, updates, resolveOutsideSet);
                AddBlobTypeRefs(attribute.ConstructorArguments, attribute.NamedArguments, module, set, updates, resolveOutsideSet);
            }

            if (owner is DeclSecurity declSecurity)
            {
                foreach (var security in declSecurity.SecurityAttributes)
                {
                    AddNamedArguments(security.AttributeType, security.NamedArguments, module, set, updates, resolveOutsideSet);
                    AddBlobTypeRefs(Array.Empty<CAArgument>(), security.NamedArguments, module, set, updates, resolveOutsideSet);
                }
            }
        }

        if (unparsed > 0)
        {
            warnings.Add(
                $"{unparsed} custom attribute(s) in {module.Name} of an in-set type could not be parsed, " +
                "so the names inside them were not rewritten.");
        }
    }

    private static void AddBlobTypeRefs(
        IList<CAArgument> positional,
        IList<CANamedArgument> named,
        ModuleDef referring,
        IReadOnlyList<ModuleDef> set,
        ReferenceUpdates updates,
        bool resolveOutsideSet)
    {
        foreach (var typeRef in TypeRefsInArguments(positional, named))
        {
            var def = FindTypeDefInSet(typeRef, referring, set, resolveOutsideSet);
            if (def != null)
                updates.TypeRefs.Add((typeRef, def));
        }
    }

    private static IEnumerable<TypeRef> TypeRefsInArguments(IList<CAArgument> positional, IList<CANamedArgument> named)
    {
        foreach (var argument in positional)
        {
            foreach (var typeRef in TypeRefsInArgument(argument))
                yield return typeRef;
        }

        foreach (var argument in named)
        {
            foreach (var typeRef in TypeRefsInSig(argument.Type))
                yield return typeRef;
            foreach (var typeRef in TypeRefsInArgument(argument.Argument))
                yield return typeRef;
        }
    }

    private static IEnumerable<TypeRef> TypeRefsInArgument(CAArgument argument)
    {
        foreach (var typeRef in TypeRefsInSig(argument.Type))
            yield return typeRef;

        switch (argument.Value)
        {
            case TypeSig sig:
                foreach (var typeRef in TypeRefsInSig(sig))
                    yield return typeRef;
                break;
            case CAArgument boxed:
                foreach (var typeRef in TypeRefsInArgument(boxed))
                    yield return typeRef;
                break;
            case IList<CAArgument> elements:
                foreach (var element in elements)
                {
                    foreach (var typeRef in TypeRefsInArgument(element))
                        yield return typeRef;
                }

                break;
        }
    }

    private static IEnumerable<TypeRef> TypeRefsInSig(TypeSig? sig)
    {
        for (; sig != null; sig = sig.Next)
        {
            switch (sig)
            {
                case GenericInstSig generic:
                    foreach (var typeRef in TypeRefsInSig(generic.GenericType))
                        yield return typeRef;
                    foreach (var argument in generic.GenericArguments)
                    {
                        foreach (var typeRef in TypeRefsInSig(argument))
                            yield return typeRef;
                    }

                    break;
                case ClassOrValueTypeSig named:
                    foreach (var typeRef in TypeRefsInType(named.TypeDefOrRef))
                        yield return typeRef;
                    break;
                case ModifierSig modifier:
                    foreach (var typeRef in TypeRefsInType(modifier.Modifier))
                        yield return typeRef;
                    break;
            }
        }
    }

    /// <summary>A type reference and the enclosing type references a nested one names as its scope.</summary>
    private static IEnumerable<TypeRef> TypeRefsInType(ITypeDefOrRef? type)
    {
        switch (type)
        {
            case TypeRef typeRef:
                yield return typeRef;
                foreach (var enclosing in TypeRefsInType(typeRef.ResolutionScope as TypeRef))
                    yield return enclosing;
                break;
            case TypeSpec spec:
                foreach (var typeRef in TypeRefsInSig(spec.TypeSig))
                    yield return typeRef;
                break;
        }
    }

    private static void AddNamedArguments(
        ITypeDefOrRef? attributeType,
        IList<CANamedArgument> arguments,
        ModuleDef referring,
        IReadOnlyList<ModuleDef> set,
        ReferenceUpdates updates,
        bool resolveOutsideSet)
    {
        if (arguments.Count == 0)
            return;

        var attributeDef = ResolveTypeInSet(attributeType, referring, set, resolveOutsideSet);
        if (attributeDef is null)
            return;

        foreach (var argument in arguments)
        {
            if (UTF8String.IsNullOrEmpty(argument.Name))
                continue;

            var member = FindNamedArgumentMember(attributeDef, argument, set, resolveOutsideSet);
            if (member != null)
                updates.NamedArguments.Add((argument, member));
        }
    }

    /// <summary>
    /// The field (<see cref="CANamedArgument.IsField"/>) or property a named argument names: the CLR looks it up
    /// on the attribute type first and then up the base chain, so a member of a base attribute is found the same way.
    /// </summary>
    private static IMemberDef? FindNamedArgumentMember(
        TypeDef attributeDef, CANamedArgument argument, IReadOnlyList<ModuleDef> set, bool resolveOutsideSet)
    {
        foreach (var (type, _) in TypeAndBases(attributeDef, set, resolveOutsideSet))
        {
            if (argument.IsField)
            {
                foreach (var field in type.Fields)
                {
                    if (field.Name == argument.Name)
                        return field;
                }
            }
            else
            {
                foreach (var property in type.Properties)
                {
                    if (property.Name == argument.Name)
                        return property;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// <paramref name="start"/> and its base types as far as they are definitions of the set (or, with
    /// <paramref name="resolveOutsideSet"/>, resolvable). A base given as a generic instantiation
    /// (<c>Base&lt;int&gt;</c>) is followed through its generic type, and each type comes with what its generic
    /// parameters stand for, written in terms of the generic parameters of <paramref name="start"/> (null: they stand
    /// for themselves, which is how a member reference to <paramref name="start"/> itself writes them).
    /// </summary>
    private static IEnumerable<(TypeDef Type, IList<TypeSig>? TypeArguments)> TypeAndBases(
        TypeDef start, IReadOnlyList<ModuleDef> set, bool resolveOutsideSet)
    {
        var seen = new HashSet<TypeDef>();
        IList<TypeSig>? arguments = null;
        for (var type = start; type != null && seen.Add(type); )
        {
            yield return (type, arguments);

            var baseType = type.BaseType;
            var next = ResolveTypeInSet(baseType, type.Module, set, resolveOutsideSet);
            if (baseType is TypeSpec { TypeSig: GenericInstSig instantiation })
            {
                // The base's generic parameters stand for the instantiation's arguments, which may mention the
                // generic parameters of `type`, which in turn stand for `arguments`.
                arguments = arguments is null
                    ? instantiation.GenericArguments
                    : instantiation.GenericArguments.Select(a => Substitute(a, arguments)!).ToList();
            }
            else
            {
                arguments = null;
            }

            type = next;
        }
    }

    /// <summary>
    /// Replaces the generic parameters (<c>!0</c>) of <paramref name="sig"/> with <paramref name="typeArguments"/>: how
    /// the CLR reads a member of a base type, <c>T Get()</c> of <c>Box&lt;T&gt;</c>, when it compares it with a reference
    /// written for a derived type, <c>int32 ()</c> for <c>IntBox : Box&lt;int&gt;</c>. Method generic parameters
    /// (<c>!!0</c>) stay. (dnlib has the same helper, but not public.)
    /// </summary>
    private static TypeSig? Substitute(TypeSig? sig, IList<TypeSig> typeArguments) =>
        ObfuscatorHelpers.SubstituteTypeArgs(sig, typeArguments);

    private static MethodSig Substitute(MethodSig sig, IList<TypeSig> typeArguments) =>
        ObfuscatorHelpers.SubstituteMethodArgs(sig, typeArguments);

    /// <summary>
    /// The definition a type reference, a definition or an instantiation of a generic type
    /// (<c>Box&lt;int&gt;</c>) names, or null when it is none of the program's own (an array, a pointer, a
    /// type outside the set). <paramref name="referring"/> is the module that holds the reference.
    /// </summary>
    private static TypeDef? ResolveTypeInSet(
        ITypeDefOrRef? type, ModuleDef referring, IReadOnlyList<ModuleDef> set, bool resolveOutsideSet) =>
        type switch
        {
            TypeDef def => def,
            TypeRef typeRef => FindTypeDefInSet(typeRef, referring, set, resolveOutsideSet),
            TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } =>
                ResolveTypeInSet(generic.TypeDefOrRef, referring, set, resolveOutsideSet),
            TypeSpec { TypeSig: ClassOrValueTypeSig plain } =>
                ResolveTypeInSet(plain.TypeDefOrRef, referring, set, resolveOutsideSet),
            _ => null
        };

    private static TypeDef? FindTypeDefInSet(
        TypeRef typeRef, ModuleDef referring, IReadOnlyList<ModuleDef> set, bool resolveOutsideSet)
    {
        var chosen = ChooseInSetModule(typeRef.DefinitionAssembly, referring, set);
        if (chosen is null)
            return resolveOutsideSet ? typeRef.ResolveTypeDef() : null;

        return FindType(chosen, typeRef);
    }

    /// <summary>
    /// The type a member reference names as its parent: the definition or reference itself, or the generic
    /// type of an instantiation (<c>Box&lt;int&gt;</c>, which is how C# refers to a member of a generic type).
    /// Null for the parents that are not a type of the program: arrays, pointers and by-ref types carry the
    /// runtime's own members (<c>Get</c>, <c>Set</c>, <c>Address</c>), never the element type's, so a reference
    /// to one must not be matched to a definition of the element type.
    /// </summary>
    private static ITypeDefOrRef? DeclaringTypeOf(MemberRef memberRef) =>
        memberRef.Class switch
        {
            TypeDef typeDef => typeDef,
            TypeRef typeRef => typeRef,
            TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } => generic.TypeDefOrRef,
            TypeSpec { TypeSig: ClassOrValueTypeSig plain } => plain.TypeDefOrRef,
            _ => null
        };

    private static bool IsInSetMemberRef(MemberRef memberRef, IReadOnlyList<ModuleDef> set)
    {
        var name = DeclaringTypeOf(memberRef)?.DefinitionAssembly?.Name?.String;
        if (string.IsNullOrEmpty(name))
            return false;

        foreach (var module in set)
        {
            if (module.Assembly?.Name?.String is { } moduleName
                && moduleName.Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static IMemberDef? FindMemberDefInSet(
        MemberRef memberRef, ModuleDef referring, IReadOnlyList<ModuleDef> set, bool resolveOutsideSet)
    {
        // A vararg call site names its target through a MemberRef whose parent is the MethodDef itself.
        if (memberRef.Class is MethodDef vararg)
            return vararg;

        var declaring = DeclaringTypeOf(memberRef);
        if (declaring is null)
            return null;

        var typeDef = ResolveTypeInSet(declaring, referring, set, resolveOutsideSet);

        if (typeDef is null)
            return resolveOutsideSet ? memberRef.Resolve() as IMemberDef : null;

        // The member is on the type the reference names or, like the CLR looks for it, on a base type. A reference
        // written for a derived type (no compiler does it, but the metadata allows it) names the base type's member the
        // way the derived type sees it: with the arguments of the base's instantiation in place of its generic parameters.
        foreach (var (type, arguments) in TypeAndBases(typeDef, set, resolveOutsideSet))
        {
            IMemberDef? found = memberRef.IsFieldRef
                ? FindField(type, arguments, memberRef)
                : FindMethod(type, arguments, memberRef);
            if (found != null)
                return found;
        }

        return null;
    }

    private static FieldDef? FindField(TypeDef type, IList<TypeSig>? typeArguments, MemberRef memberRef)
    {
        if (typeArguments is null)
            return type.FindField(memberRef.Name, memberRef.FieldSig);

        var comparer = new SigComparer();
        foreach (var field in type.Fields)
        {
            if (field.Name == memberRef.Name
                && comparer.Equals(new FieldSig(Substitute(field.FieldSig.Type, typeArguments)), memberRef.FieldSig))
                return field;
        }

        return null;
    }

    private static MethodDef? FindMethod(TypeDef type, IList<TypeSig>? typeArguments, MemberRef memberRef)
    {
        if (typeArguments is null)
            return type.FindMethod(memberRef.Name, memberRef.MethodSig);

        // Substitution can make several methods share the reference's signature: Pick(T) and Pick(int) are
        // different methods on Base<T> and the same method shape on Base<int>. CoreCLR then prefers a virtual
        // match over a non-virtual one and, within that group, the last method in metadata order. Taking the
        // first match renames the reference to the other method, and the call runs that method instead.
        var comparer = new SigComparer();
        MethodDef? match = null;
        foreach (var method in type.Methods)
        {
            if (method.Name != memberRef.Name
                || !comparer.Equals(Substitute(method.MethodSig, typeArguments), memberRef.MethodSig))
                continue;

            if (match is null || PreferCollapsedMethod(method, match))
                match = method;
        }

        return match;
    }

    /// <summary>
    /// <paramref name="candidate"/> is the match CoreCLR would keep when both methods share a signature after
    /// substitution. A virtual method beats a non-virtual one. Otherwise the later method wins, because this is
    /// called as the type's methods are walked in metadata order.
    /// </summary>
    private static bool PreferCollapsedMethod(MethodDef candidate, MethodDef current)
    {
        if (candidate.IsVirtual != current.IsVirtual)
            return candidate.IsVirtual;

        return true;
    }

    private static TypeDef? FindExportedTypeInSet(
        ExportedType exported, ModuleDef referring, IReadOnlyList<ModuleDef> set, bool resolveOutsideSet)
    {
        if (exported.Implementation is ExportedType parentExported)
        {
            var enclosing = FindExportedTypeInSet(parentExported, referring, set, resolveOutsideSet);
            if (enclosing is null)
                return null;

            foreach (var nested in enclosing.NestedTypes)
            {
                if (nested.Name == exported.TypeName)
                    return nested;
            }

            return null;
        }

        var chosen = ChooseInSetModule(exported.DefinitionAssembly, referring, set);
        if (chosen is null)
            return resolveOutsideSet ? exported.Resolve() : null;

        return FindType(chosen, exported.TypeNamespace, exported.TypeName);
    }

    private static ModuleDef? ChooseInSetModule(IAssembly? assembly, ModuleDef referring, IReadOnlyList<ModuleDef> set)
    {
        var name = assembly?.Name?.String;
        if (string.IsNullOrEmpty(name))
            return referring;

        List<ModuleDef>? candidates = null;
        foreach (var module in set)
        {
            if (module.Assembly?.Name?.String is not { } moduleName)
                continue;
            if (!moduleName.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            candidates ??= new List<ModuleDef>();
            candidates.Add(module);
        }

        if (candidates is null || candidates.Count == 0)
            return null;
        if (candidates.Count == 1)
            return candidates[0];

        var tfm = ClosedSetPath.FindTfmSegment(referring.Location);
        foreach (var candidate in candidates)
        {
            if (string.Equals(ClosedSetPath.FindTfmSegment(candidate.Location), tfm, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return candidates[0];
    }

    private static TypeDef? FindType(ModuleDef module, TypeRef typeRef)
    {
        // Nested TypeRefs carry an empty namespace and the enclosing type as their
        // resolution scope. Matching only the simple name collapses two nested types
        // that share that name (Enumerator, Builder, ...).
        if (typeRef.ResolutionScope is TypeRef enclosingRef)
        {
            var enclosing = FindType(module, enclosingRef);
            if (enclosing is null)
                return null;

            foreach (var nested in enclosing.NestedTypes)
            {
                if (nested.Name == typeRef.Name)
                    return nested;
            }

            return null;
        }

        return FindType(module, typeRef.Namespace, typeRef.Name);
    }

    private static TypeDef? FindType(ModuleDef module, UTF8String? ns, UTF8String? name)
    {
        foreach (var type in module.Types)
        {
            if (type.Name == name && type.Namespace == ns)
                return type;
        }

        return null;
    }

    private static string MethodSymbolKey(TypeDef type, MethodDef method)
    {
        var signature = method.MethodSig?.ToString() ?? "";
        return $"Method:{type.FullName}.{method.Name}({signature})";
    }

    private static Dictionary<TypeDef, string> SnapshotRuntimeNames(ModuleDef module)
    {
        var names = new Dictionary<TypeDef, string>();
        foreach (var type in module.GetTypes())
            names[type] = RuntimeFullName(type);
        return names;
    }

    /// <summary>
    /// Runtime <see cref="Type.FullName"/> uses <c>+</c> for nested types. dnlib uses <c>/</c>.
    /// WinForms resource names are the runtime full name plus <c>.resources</c>.
    /// </summary>
    private static string RuntimeFullName(TypeDef type)
    {
        if (type.DeclaringType is { } parent)
            return RuntimeFullName(parent) + "+" + type.Name.String;

        var ns = type.Namespace?.String ?? "";
        return ns.Length == 0 ? type.Name.String : ns + "." + type.Name.String;
    }

    private static void RenameDerivedResources(
        ModuleDef module,
        Dictionary<TypeDef, string> oldRuntimeNames,
        PipelineContext context)
    {
        if (module.Resources.Count == 0 || oldRuntimeNames.Count == 0)
            return;

        var preservedResources = FindResxResourceNames(module, oldRuntimeNames, context);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (type, oldName) in oldRuntimeNames)
        {
            var newName = RuntimeFullName(type);
            if (string.Equals(oldName, newName, StringComparison.Ordinal))
                continue;

            var oldResName = oldName + ".resources";
            if (preservedResources.Contains(oldResName))
                continue;

            map[oldResName] = newName + ".resources";
        }

        if (map.Count == 0)
            return;

        var renamed = new List<(string OldName, string NewName)>();
        foreach (var resource in module.Resources)
        {
            if (map.TryGetValue(resource.Name, out var updated))
            {
                renamed.Add((resource.Name.String, updated));
                resource.Name = updated;
            }
        }

        if (renamed.Count == 0)
            return;

        if (context.ResourceRenameCallbacks.TryGetValue(module, out var callback))
        {
            foreach (var (oldName, newName) in renamed)
                callback(oldName, newName);
        }

        if (!context.ResourceDecryptorCctors.TryGetValue(module, out var cctor) ||
            cctor.Body is null)
        {
            return;
        }

        var renamedMap = renamed.ToDictionary(r => r.OldName, r => r.NewName, StringComparer.Ordinal);
        var updatedCctor = false;
        foreach (var instr in cctor.Body.Instructions)
        {
            if (instr.OpCode == OpCodes.Ldstr &&
                instr.Operand is string literal &&
                renamedMap.TryGetValue(literal, out var updatedLiteral))
            {
                instr.Operand = updatedLiteral;
                updatedCctor = true;
            }
        }

        if (updatedCctor)
            cctor.Body.UpdateInstructionOffsets();
    }

    /// <summary>
    /// Finds <c>&lt;TypeFullName&gt;.resources</c> names referenced via
    /// <c>new System.Resources.ResourceManager(string, Assembly)</c> (strongly typed <c>.resx</c> classes).
    /// Those lookups use the original base name string (which may already have been encrypted at P10),
    /// so their embedded <c>.resources</c> manifest names must stay unrenamed.
    /// </summary>
    private static HashSet<string> FindResxResourceNames(
        ModuleDef module,
        Dictionary<TypeDef, string> oldRuntimeNames,
        PipelineContext context)
    {
        var preserved = new HashSet<string>(StringComparer.Ordinal);
        var allOldNames = new HashSet<string>(oldRuntimeNames.Values, StringComparer.Ordinal);
        var existingResources = new HashSet<string>(
            module.Resources.Select(r => r.Name.String),
            StringComparer.Ordinal);

        foreach (var type in module.GetTypes())
        {
            if (RuntimeInjection.IsInjectedHelper(context, type))
                continue;

            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                var constructsResourceManager = false;
                var readsTypeFullName = false;
                List<string>? literals = null;

                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.OpCode == OpCodes.Ldstr && instr.Operand is string s)
                    {
                        literals ??= new List<string>();
                        literals.Add(s);
                    }
                    else if (instr.OpCode == OpCodes.Newobj &&
                             instr.Operand is IMethod ctor &&
                             ctor.Name == ".ctor" &&
                             ctor.DeclaringType?.FullName == "System.Resources.ResourceManager" &&
                             ctor.MethodSig is { Params.Count: >= 2 } sig &&
                             sig.Params[0].RemovePinnedAndModifiers().ElementType == ElementType.String)
                    {
                        constructsResourceManager = true;
                    }
                    else if (instr.Operand is IMethod called &&
                             called.Name == "get_FullName" &&
                             called.DeclaringType?.FullName == "System.Type")
                    {
                        readsTypeFullName = true;
                    }
                }

                if (!constructsResourceManager)
                    continue;

                var matchedLiteral = false;
                if (literals != null)
                {
                    foreach (var literal in literals)
                    {
                        if (allOldNames.Contains(literal))
                        {
                            preserved.Add(literal + ".resources");
                            matchedLiteral = true;
                        }
                    }
                }

                // If StringEncryption already encrypted the base name literal before SymbolRenaming ran,
                // preserve the declaring strongly-typed .resx class's resource when it exists in module.Resources
                // (even if other short ldstr literals remain in the method) and no dynamic FullName is used.
                if (!matchedLiteral &&
                    !readsTypeFullName &&
                    oldRuntimeNames.TryGetValue(type, out var ownerOldName) &&
                    existingResources.Contains(ownerOldName + ".resources"))
                {
                    preserved.Add(ownerOldName + ".resources");
                }
            }
        }

        return preserved;
    }

    private static bool TryGetDefaultMemberName(CustomAttribute attr, out string? value)
    {
        value = null;
        var attrName = attr.AttributeType?.Name?.String ?? "";
        if (attrName != "DefaultMemberAttribute" &&
            !attr.TypeFullName.EndsWith(".DefaultMemberAttribute", StringComparison.Ordinal))
            return false;
        if (attr.ConstructorArguments.Count == 0)
            return false;

        value = attr.ConstructorArguments[0].Value switch
        {
            UTF8String utf => utf.String,
            string text => text,
            _ => null
        };
        return value != null;
    }

    private static bool HasDefaultMember(TypeDef type, string memberName)
    {
        if (!type.HasCustomAttributes)
            return false;

        foreach (var attr in type.CustomAttributes)
        {
            if (TryGetDefaultMemberName(attr, out var current) &&
                string.Equals(current, memberName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void SyncDefaultMember(PropertyDef property, string newName)
    {
        var type = property.DeclaringType;
        if (type is null || !type.HasCustomAttributes)
            return;

        var oldName = property.Name.String;
        foreach (var attr in type.CustomAttributes)
        {
            if (!TryGetDefaultMemberName(attr, out var current))
                continue;
            if (!string.Equals(current, oldName, StringComparison.Ordinal))
                continue;

            var arg = attr.ConstructorArguments[0];
            attr.ConstructorArguments[0] = new CAArgument(arg.Type, new UTF8String(newName));
        }
    }

    /// <summary>
    /// Yields the MemberRef instances the writer will emit.
    /// dnlib does not cache MemberRefs whose signatures contain generic parameters
    /// (<see cref="ModuleDef.GetMemberRefs"/> and <see cref="ModuleDefMD.ResolveMemberRef(uint)"/>
    /// both return a new copy). Mutating that copy leaves CIL / MethodSpec operands unchanged.
    /// Walk table RIDs for cached non-generic rows, then every place a MemberRef is held by an object
    /// the writer reaches: CIL operands, <see cref="MethodSpec.Method"/>, custom attribute constructors
    /// and method overrides. Non-<see cref="ModuleDefMD"/> modules fall back to
    /// <see cref="ModuleDef.GetMemberRefs"/> plus the same walk.
    /// </summary>
    private static IEnumerable<MemberRef> EnumerateMemberRefs(ModuleDef module)
    {
        if (module is ModuleDefMD md)
        {
            var rows = md.TablesStream.MemberRefTable.Rows;
            for (uint rid = 1; rid <= rows; rid++)
            {
                var memberRef = md.ResolveMemberRef(rid);
                if (memberRef != null)
                    yield return memberRef;
            }

            var methodSpecRows = md.TablesStream.MethodSpecTable.Rows;
            for (uint rid = 1; rid <= methodSpecRows; rid++)
            {
                var spec = md.ResolveMethodSpec(rid);
                if (spec?.Method is MemberRef fromSpec)
                    yield return fromSpec;
            }
        }
        else
        {
            foreach (var memberRef in module.GetMemberRefs())
                yield return memberRef;
        }

        foreach (var owner in CustomAttributeOwners(module))
        {
            foreach (var attribute in owner.CustomAttributes)
            {
                if (attribute.Constructor is MemberRef constructor)
                    yield return constructor;
            }
        }

        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                foreach (var methodOverride in method.Overrides)
                {
                    if (methodOverride.MethodDeclaration is MemberRef declaration)
                        yield return declaration;
                    if (methodOverride.MethodBody is MemberRef body)
                        yield return body;
                }

                if (method.Body is null)
                    continue;

                foreach (var instruction in method.Body.Instructions)
                {
                    switch (instruction.Operand)
                    {
                        case MemberRef memberRef:
                            yield return memberRef;
                            break;
                        case MethodSpec { Method: MemberRef fromSpec }:
                            yield return fromSpec;
                            break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Everything of <paramref name="module"/> that carries custom attributes and that the writer reaches:
    /// the module and assembly, the types with their interface implementations, generic parameters (and their
    /// constraints), fields, properties, events, methods, parameters and return values, declarative security,
    /// exported types, resources, and the assembly, module and type references.
    /// </summary>
    private static IEnumerable<IHasCustomAttribute> CustomAttributeOwners(ModuleDef module)
    {
        yield return module;
        if (module.Assembly is { } assembly)
        {
            yield return assembly;
            foreach (var security in assembly.DeclSecurities)
                yield return security;
        }

        foreach (var exported in module.ExportedTypes)
            yield return exported;
        foreach (var resource in module.Resources)
            yield return resource;
        foreach (var assemblyRef in module.GetAssemblyRefs())
            yield return assemblyRef;
        foreach (var moduleRef in module.GetModuleRefs())
            yield return moduleRef;
        foreach (var typeRef in module.GetTypeRefs())
            yield return typeRef;

        foreach (var type in module.GetTypes())
        {
            yield return type;
            foreach (var security in type.DeclSecurities)
                yield return security;
            foreach (var implementation in type.Interfaces)
                yield return implementation;
            foreach (var owner in GenericParameterOwners(type.GenericParameters))
                yield return owner;
            foreach (var field in type.Fields)
                yield return field;
            foreach (var property in type.Properties)
                yield return property;
            foreach (var evt in type.Events)
                yield return evt;

            foreach (var method in type.Methods)
            {
                yield return method;
                foreach (var security in method.DeclSecurities)
                    yield return security;
                foreach (var owner in GenericParameterOwners(method.GenericParameters))
                    yield return owner;
                foreach (var parameter in method.ParamDefs)
                    yield return parameter;
            }
        }
    }

    /// <summary>
    /// The member references, method specifications and type specifications the code and the type definitions hold,
    /// as the instances the writer emits (see <see cref="EnumerateMemberRefs"/>). They can carry attributes
    /// like any other row.
    /// </summary>
    private static IEnumerable<IHasCustomAttribute> ReferenceCustomAttributeOwners(ModuleDef module)
    {
        var seen = new HashSet<object>(System.Collections.Generic.ReferenceEqualityComparer.Instance);

        foreach (var memberRef in EnumerateMemberRefs(module))
        {
            if (seen.Add(memberRef))
                yield return memberRef;
            if (memberRef.Class is TypeSpec parent && seen.Add(parent))
                yield return parent;
        }

        foreach (var type in module.GetTypes())
        {
            if (type.BaseType is TypeSpec baseSpec && seen.Add(baseSpec))
                yield return baseSpec;
            foreach (var implementation in type.Interfaces)
            {
                if (implementation.Interface is TypeSpec interfaceSpec && seen.Add(interfaceSpec))
                    yield return interfaceSpec;
            }

            foreach (var method in type.Methods)
            {
                if (method.Body is null)
                    continue;

                foreach (var instruction in method.Body.Instructions)
                {
                    switch (instruction.Operand)
                    {
                        case TypeSpec typeSpec when seen.Add(typeSpec):
                            yield return typeSpec;
                            break;
                        case MethodSpec methodSpec:
                            if (seen.Add(methodSpec))
                                yield return methodSpec;
                            if (methodSpec.Method is MemberRef { Class: TypeSpec genericParent } && seen.Add(genericParent))
                                yield return genericParent;
                            break;
                    }
                }
            }
        }
    }

    private static IEnumerable<IHasCustomAttribute> GenericParameterOwners(IList<GenericParam> parameters)
    {
        foreach (var parameter in parameters)
        {
            yield return parameter;
            foreach (var constraint in parameter.GenericParamConstraints)
                yield return constraint;
        }
    }

    /// <summary>
    /// Identity comparer: dnlib copies of generic MemberRefs are different objects;
    /// value equality would drop the instance the writer emits.
    /// </summary>
    private sealed class ReferenceEqualityComparer : IEqualityComparer<MemberRef>
    {
        public static readonly ReferenceEqualityComparer Instance = new();

        public bool Equals(MemberRef? x, MemberRef? y) => ReferenceEquals(x, y);

        public int GetHashCode(MemberRef? obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>What <see cref="SnapshotReferences"/> found, to be applied once the definitions carry their new names.</summary>
    private sealed class ReferenceUpdates
    {
        public List<(TypeRef Ref, TypeDef Def)> TypeRefs { get; } = new();
        public List<(MemberRef Ref, IMemberDef Def)> MemberRefs { get; } = new();
        public List<(ExportedType Ref, TypeDef Def)> ExportedTypes { get; } = new();
        public List<(CANamedArgument Argument, IMemberDef Def)> NamedArguments { get; } = new();
    }

    private static void ApplyReferenceUpdates(ReferenceUpdates updates)
    {
        foreach (var (typeRef, def) in updates.TypeRefs)
        {
            if (typeRef.Name != def.Name)
                typeRef.Name = def.Name;
            // Nested TypeRefs keep an empty namespace; the enclosing TypeRef owns the namespace.
            if (typeRef.ResolutionScope is TypeRef)
                continue;
            if (typeRef.Namespace != def.Namespace)
                typeRef.Namespace = def.Namespace;
        }

        foreach (var (memberRef, def) in updates.MemberRefs)
        {
            if (memberRef.Name != def.Name)
                memberRef.Name = def.Name;
        }

        foreach (var (exported, def) in updates.ExportedTypes)
        {
            if (exported.TypeName != def.Name)
                exported.TypeName = def.Name;
            if (exported.Implementation is ExportedType)
                continue;
            if (exported.TypeNamespace != def.Namespace)
                exported.TypeNamespace = def.Namespace;
        }

        // A property is renamed together with its accessors; the argument names the PROPERTY, not get_/set_.
        foreach (var (argument, def) in updates.NamedArguments)
        {
            if (argument.Name != def.Name)
                argument.Name = def.Name;
        }
    }

    private sealed class ClosedSetRenamePlan
    {
        public Stopwatch Stopwatch { get; } = new();
        public ObfuscationStatistics Statistics { get; } = new();
        public ReferenceUpdates ReferenceUpdates { get; } = new();
        public Dictionary<TypeDef, string> TypeRenames { get; } = new();
        public Dictionary<MethodDef, string> MethodRenames { get; } = new();
        public Dictionary<FieldDef, string> FieldRenames { get; } = new();
        public Dictionary<PropertyDef, string> PropertyRenames { get; } = new();
        public Dictionary<EventDef, string> EventRenames { get; } = new();
        public Dictionary<GenericParam, string> GenericParamRenames { get; } = new();
        public Dictionary<string, List<TypeDef>> NamespaceTargets { get; } = new(StringComparer.Ordinal);
        public List<MethodDef> ParameterRenameMethods { get; } = new();
        public List<(TypeDef Type, List<MethodDef> Methods)> OverloadMethodCandidates { get; } = new();
        public IReadOnlySet<string>? ModuleXamlTypes { get; set; }
        public int XamlBindableSeen { get; set; }
    }

    private sealed record ModuleRenameScope(
        ModuleDef Module,
        NamingMode Mode,
        PipelineContext Context,
        Dictionary<TypeDef, string> TypeRenames,
        Dictionary<MethodDef, string> MethodRenames,
        Dictionary<FieldDef, string> FieldRenames,
        Dictionary<PropertyDef, string> PropertyRenames,
        Dictionary<EventDef, string> EventRenames,
        List<(TypeDef Type, List<MethodDef> Methods)> OverloadMethodCandidates,
        bool UseXamlNames);

    private sealed record VirtualRenameScope(
        ModuleDef Module,
        ObfySettings Settings,
        PipelineContext Context,
        Dictionary<MethodDef, string> MethodRenames,
        List<MethodDef> ParameterRenameMethods,
        IReadOnlySet<string>? ModuleXamlTypes,
        IReadOnlySet<string>? ClosedSetBamlTypes,
        IReadOnlySet<string>? ContextXamlTypes,
        XamlRewritePlan? RewritePlan,
        bool UseXamlNames,
        FrameworkPreservationPlan? FrameworkPlan = null,
        bool PreserveFriendInternals = false);

    private void AssignInternalVirtualMethodNames(
        IReadOnlyList<VirtualRenameScope> scopes,
        VirtualSlotGraph virtualGraph)
    {
        var scopeByModule = new Dictionary<ModuleDef, VirtualRenameScope>(scopes.Count);
        foreach (var scope in scopes)
            scopeByModule[scope.Module] = scope;

        var sigComparer = new SigComparer();
        foreach (var family in virtualGraph.GetFamilies())
        {
            if (family.IsBlocked || family.Members.Count == 0)
                continue;

            var allEligible = true;
            foreach (var member in family.Members)
            {
                if (member.Module is null ||
                    !scopeByModule.TryGetValue(member.Module, out var scope) ||
                    !scope.Settings.SymbolRenaming.Enabled ||
                    !scope.Settings.SymbolRenaming.RenameMethods ||
                    !scope.Settings.SymbolRenaming.RenameInternalVirtuals ||
                    !CanRenameVirtualFamilyMember(member, scope))
                {
                    allEligible = false;
                    break;
                }
            }

            if (!allEligible)
                continue;

            var representative = family.Members[0];
            var repScope = scopeByModule[representative.Module];
            var mode = repScope.Settings.SymbolRenaming.Mode;
            var familyUseXamlNames = family.Members.Any(m => scopeByModule.TryGetValue(m.Module, out var s) && s.UseXamlNames);
            var sharedName = GenerateName(representative.Name, mode, familyUseXamlNames);

            // Detect any rare same-type same-signature collision when two explicit overrides on one
            // type were unified transitively through another type's implicit implementation.
            var assignedNames = new Dictionary<MethodDef, string>(family.Members.Count);
            var collisionAborted = false;
            foreach (var byType in family.Members.GroupBy(static m => m.DeclaringType))
            {
                var seenSigs = new List<MethodSig?>();
                foreach (var member in byType.OrderBy(static m => m.HasOverrides ? 1 : 0))
                {
                    var collides = seenSigs.Any(s => sigComparer.Equals(s, member.MethodSig));
                    if (!collides)
                    {
                        seenSigs.Add(member.MethodSig);
                        assignedNames[member] = sharedName;
                    }
                    else if (member.HasOverrides && member.IsPrivate && member.IsFinal)
                    {
                        // True C# explicit interface implementations are private + final and bind by metadata token.
                        assignedNames[member] = GenerateName(member.Name, mode, familyUseXamlNames);
                    }
                    else
                    {
                        collisionAborted = true;
                        break;
                    }
                }

                if (collisionAborted)
                    break;
            }

            if (collisionAborted)
                continue;

            foreach (var member in family.Members)
            {
                var scope = scopeByModule[member.Module];
                var newName = assignedNames[member];
                scope.MethodRenames[member] = newName;
                scope.Context.SymbolMap[MethodSymbolKey(member.DeclaringType, member)] = newName;
                if (scope.Settings.SymbolRenaming.RenameParameters)
                    scope.ParameterRenameMethods.Add(member);
            }
        }
    }

    private static bool CanRenameVirtualFamilyMember(MethodDef member, VirtualRenameScope scope)
    {
        var type = member.DeclaringType;
        if (type is null)
            return false;

        if (ObfuscatorHelpers.IsDelegateType(type))
            return false;

        if (ShouldSkipType(
                type,
                scope.Context,
                scope.Settings.Exclusions,
                scope.Settings.Inclusions,
                scope.Context.Warnings))
        {
            return false;
        }

        if (member.IsConstructor || member.IsStaticConstructor ||
            member.IsRuntimeSpecialName || member.IsSpecialName ||
            member.IsPinvokeImpl)
        {
            return false;
        }

        var settings = scope.Settings.SymbolRenaming;
        if (!settings.RenameEntryPoint && type.Module.EntryPoint == member)
            return false;

        if (settings.PreservePublicApi && IsExternallyVisible(member))
            return false;

        if (scope.PreserveFriendInternals &&
            !IsRenamableInjectedHelper(scope.Context, type) &&
            InternalsVisibleToClosure.IsFriendVisible(member))
            return false;

        if (ObfuscatorHelpers.MethodMatchesExclusion(member, scope.Settings.Exclusions))
            return false;

        if (IsMemberProtected(member, scope.Settings.Exclusions, scope.Context.Warnings))
            return false;

        if (PlatformExclusions.ShouldPreserveMemberNameForProfile(member, scope.Settings.RuntimeProfile))
            return false;

        if (scope.FrameworkPlan?.ShouldPreserveMethod(member) == true)
            return false;

        var effectiveInclusions = IsRenamableInjectedHelper(scope.Context, type)
            ? EmptyInclusions
            : scope.Settings.Inclusions;
        if (!ObfuscationAttributeRules.MatchesInclusions(type, member, effectiveInclusions))
            return false;

        var xamlPreservation = GetXamlPreservation(
            type,
            scope.ModuleXamlTypes,
            scope.ClosedSetBamlTypes,
            scope.ContextXamlTypes,
            scope.RewritePlan);
        if (IsMethodPreservedForXaml(member, settings, xamlPreservation, scope.RewritePlan))
            return false;

        if (scope.MethodRenames.ContainsKey(member))
            return false;

        return true;
    }

    private sealed class VirtualSlotGraph
    {
        private readonly IReadOnlyList<ModuleDef> _set;
        private readonly HashSet<ModuleDef> _inSetModules;
        private readonly Dictionary<MethodDef, MethodDef> _parent = new();
        private readonly HashSet<MethodDef> _blockedMethods = new();
        private readonly HashSet<TypeDef> _unresolvedAncestorTypes = new();
        private readonly HashSet<TypeDef> _unresolvedInterfaceTypes = new();

        private VirtualSlotGraph(IReadOnlyList<ModuleDef> set)
        {
            _set = set;
            _inSetModules = new HashSet<ModuleDef>(set);
        }

        public bool Contains(MethodDef method) => _parent.ContainsKey(method);

        public static VirtualSlotGraph Build(IReadOnlyList<ModuleDef> set)
        {
            var graph = new VirtualSlotGraph(set);
            graph.BuildCore();
            return graph;
        }

        public List<(List<MethodDef> Members, bool IsBlocked)> GetFamilies()
        {
            var groups = new Dictionary<MethodDef, List<MethodDef>>();
            var blockedRoots = new HashSet<MethodDef>();

            foreach (var member in _parent.Keys)
            {
                var root = Find(member);
                if (!groups.TryGetValue(root, out var list))
                {
                    list = new List<MethodDef>();
                    groups[root] = list;
                }

                list.Add(member);
                if (_blockedMethods.Contains(member))
                    blockedRoots.Add(root);
            }

            var families = new List<(List<MethodDef>, bool)>(groups.Count);
            foreach (var (root, members) in groups)
                families.Add((members, blockedRoots.Contains(root)));
            return families;
        }

        private void BuildCore()
        {
            var comparer = new SigComparer();

            foreach (var module in _set)
            {
                foreach (var type in module.GetTypes())
                {
                    CheckUnresolvedAncestors(type);
                    CheckUnresolvedInterfaces(type);
                }
            }

            foreach (var module in _set)
            {
                foreach (var type in module.GetTypes())
                {
                    var typeHasUnresolved = _unresolvedAncestorTypes.Contains(type) ||
                                            _unresolvedInterfaceTypes.Contains(type);

                    foreach (var method in type.Methods)
                    {
                        if (!method.IsVirtual && !method.HasOverrides)
                            continue;

                        EnsureNode(method);
                        if (typeHasUnresolved)
                            MarkBlocked(method);
                    }

                    if (_unresolvedInterfaceTypes.Contains(type))
                    {
                        foreach (var (ancType, _) in TypeAndBases(type, _set, resolveOutsideSet: true))
                        {
                            if (ancType.Module is null || !_inSetModules.Contains(ancType.Module))
                                continue;

                            foreach (var candidate in ancType.Methods)
                            {
                                if (candidate.IsPublic && (candidate.IsVirtual || candidate.IsStatic))
                                    MarkBlocked(candidate);
                            }
                        }
                    }

                    HashSet<MethodDef>? explicitDeclsForType = null;
                    foreach (var method in type.Methods)
                    {
                        if (!method.HasOverrides)
                            continue;

                        EnsureNode(method);
                        foreach (var ov in method.Overrides)
                        {
                            if (ov.MethodBody is MethodDef bodyDef)
                            {
                                if (IsInSet(bodyDef))
                                    Union(method, bodyDef);
                                else
                                    MarkBlocked(method);
                            }
                            else if (ov.MethodBody is MemberRef bodyRef)
                            {
                                var resolvedBody = FindMemberDefInSet(bodyRef, module, _set, resolveOutsideSet: true) as MethodDef;
                                if (resolvedBody is not null && IsInSet(resolvedBody))
                                    Union(method, resolvedBody);
                                else
                                    MarkBlocked(method);
                            }
                            else if (ov.MethodBody is not null)
                            {
                                MarkBlocked(method);
                            }

                            if (ov.MethodDeclaration is MethodDef declDef)
                            {
                                explicitDeclsForType ??= new HashSet<MethodDef>();
                                explicitDeclsForType.Add(declDef);
                                if (IsInSet(declDef))
                                    Union(method, declDef);
                                else
                                    MarkBlocked(method);
                            }
                            else if (ov.MethodDeclaration is MemberRef declRef)
                            {
                                var resolvedDecl = FindMemberDefInSet(declRef, module, _set, resolveOutsideSet: true) as MethodDef;
                                if (resolvedDecl is not null)
                                {
                                    explicitDeclsForType ??= new HashSet<MethodDef>();
                                    explicitDeclsForType.Add(resolvedDecl);
                                    if (IsInSet(resolvedDecl))
                                        Union(method, resolvedDecl);
                                    else
                                        MarkBlocked(method);
                                }
                                else
                                {
                                    MarkBlocked(method);
                                }
                            }
                            else if (ov.MethodDeclaration is not null)
                            {
                                MarkBlocked(method);
                            }
                        }
                    }

                    if (!type.IsInterface)
                    {
                        foreach (var method in type.Methods)
                        {
                            if (!method.IsVirtual || method.IsNewSlot)
                                continue;

                            if (method.MethodSig is null)
                            {
                                MarkBlocked(method);
                                continue;
                            }

                            var matchedBase = false;
                            foreach (var (ancType, ancArgs) in TypeAndBases(type, _set, resolveOutsideSet: true).Skip(1))
                            {
                                foreach (var baseMethod in ancType.Methods)
                                {
                                    if (!baseMethod.IsVirtual ||
                                        baseMethod.IsPrivate ||
                                        baseMethod.Name != method.Name ||
                                        baseMethod.MethodSig is null)
                                    {
                                        continue;
                                    }

                                    var baseSig = ancArgs is null
                                        ? baseMethod.MethodSig
                                        : Substitute(baseMethod.MethodSig, ancArgs);
                                    if (!comparer.Equals(baseSig, method.MethodSig))
                                        continue;

                                    if (IsInSet(baseMethod))
                                        Union(method, baseMethod);
                                    else
                                        MarkBlocked(method);

                                    matchedBase = true;
                                }

                                if (matchedBase)
                                    break;
                            }

                            if (!matchedBase)
                                MarkBlocked(method);
                        }
                    }

                    if (type.Interfaces.Count > 0 && !type.IsInterface)
                    {
                        foreach (var (ifaceType, ifaceArgs) in CollectTypeInterfaces(type))
                        {
                            foreach (var ifaceMethod in ifaceType.Methods)
                            {
                                if (ifaceMethod.MethodSig is null)
                                    continue;

                                if (explicitDeclsForType is not null && explicitDeclsForType.Contains(ifaceMethod))
                                    continue;

                                var targetSig = ifaceArgs is null
                                    ? ifaceMethod.MethodSig
                                    : Substitute(ifaceMethod.MethodSig, ifaceArgs);

                                var matchedImpl = false;
                                foreach (var (ancType, ancArgs) in TypeAndBases(type, _set, resolveOutsideSet: true))
                                {
                                    foreach (var candidate in ancType.Methods)
                                    {
                                        if (!candidate.IsPublic ||
                                            (!ifaceMethod.IsStatic && !candidate.IsVirtual) ||
                                            candidate.IsStatic != ifaceMethod.IsStatic ||
                                            candidate.Name != ifaceMethod.Name ||
                                            candidate.MethodSig is null)
                                        {
                                            continue;
                                        }

                                        var candidateSig = ancArgs is null
                                            ? candidate.MethodSig
                                            : Substitute(candidate.MethodSig, ancArgs);
                                        if (!comparer.Equals(candidateSig, targetSig))
                                            continue;

                                        if (IsInSet(candidate) && IsInSet(ifaceMethod))
                                        {
                                            Union(candidate, ifaceMethod);
                                        }
                                        else
                                        {
                                            if (IsInSet(candidate))
                                                MarkBlocked(candidate);
                                            if (IsInSet(ifaceMethod))
                                                MarkBlocked(ifaceMethod);
                                        }

                                        matchedImpl = true;
                                    }

                                    if (matchedImpl)
                                        break;
                                }

                                if (!matchedImpl && _unresolvedAncestorTypes.Contains(type) && IsInSet(ifaceMethod))
                                    MarkBlocked(ifaceMethod);
                            }
                        }
                    }
                }
            }
        }

        private void CheckUnresolvedAncestors(TypeDef type)
        {
            var seen = new HashSet<TypeDef> { type };
            var current = type;
            while (current.BaseType is { } baseRef)
            {
                var unwrapped = baseRef switch
                {
                    TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } => generic.TypeDefOrRef,
                    TypeSpec { TypeSig: ClassOrValueTypeSig plain } => plain.TypeDefOrRef,
                    _ => baseRef
                };

                var fullName = unwrapped?.FullName;
                if (fullName is "System.Object" or "System.ValueType" or "System.Enum" or "System.Delegate" or "System.MulticastDelegate")
                    return;

                var resolved = ResolveTypeInSet(baseRef, current.Module, _set, resolveOutsideSet: true);
                if (resolved is null)
                {
                    _unresolvedAncestorTypes.Add(type);
                    return;
                }

                if (!seen.Add(resolved))
                    return;

                current = resolved;
            }
        }

        private void CheckUnresolvedInterfaces(TypeDef type)
        {
            if (type.Interfaces.Count == 0)
                return;

            var queue = new Queue<(ITypeDefOrRef Interface, ModuleDef Referring)>();
            foreach (var iface in type.Interfaces)
            {
                if (iface.Interface is not null)
                    queue.Enqueue((iface.Interface, type.Module));
            }

            var seen = new HashSet<TypeDef>();
            while (queue.Count > 0)
            {
                var (ifaceRef, referring) = queue.Dequeue();
                var resolved = ResolveTypeInSet(ifaceRef, referring, _set, resolveOutsideSet: true);
                if (resolved is null)
                {
                    _unresolvedInterfaceTypes.Add(type);
                    return;
                }

                if (!seen.Add(resolved))
                    continue;

                foreach (var baseIface in resolved.Interfaces)
                {
                    if (baseIface.Interface is not null)
                        queue.Enqueue((baseIface.Interface, resolved.Module));
                }
            }
        }

        private IEnumerable<(TypeDef Type, IList<TypeSig>? Arguments)> CollectTypeInterfaces(TypeDef type)
        {
            var queue = new Queue<(ITypeDefOrRef Interface, ModuleDef Referring, IList<TypeSig>? ParentArguments)>();
            foreach (var iface in type.Interfaces)
            {
                if (iface.Interface is not null)
                    queue.Enqueue((iface.Interface, type.Module, null));
            }

            var visited = new HashSet<(TypeDef Type, IList<TypeSig>? Arguments)>(
                ObfuscatorHelpers.InterfaceInstantiationComparer.Instance);
            while (queue.Count > 0)
            {
                var (ifaceRef, referring, parentArgs) = queue.Dequeue();
                var resolved = ResolveTypeInSet(ifaceRef, referring, _set, resolveOutsideSet: true);
                if (resolved is null)
                    continue;

                IList<TypeSig>? typeArgs = null;
                if (ifaceRef is TypeSpec { TypeSig: GenericInstSig instantiation })
                {
                    typeArgs = parentArgs is null
                        ? instantiation.GenericArguments
                        : instantiation.GenericArguments.Select(a => Substitute(a, parentArgs)!).ToList();
                }

                if (!visited.Add((resolved, typeArgs)))
                    continue;

                yield return (resolved, typeArgs);

                foreach (var baseIface in resolved.Interfaces)
                {
                    if (baseIface.Interface is not null)
                        queue.Enqueue((baseIface.Interface, resolved.Module, typeArgs));
                }
            }
        }

        private bool IsInSet(MethodDef method) =>
            method.Module is not null && _inSetModules.Contains(method.Module);

        private void EnsureNode(MethodDef method)
        {
            if (IsInSet(method) && !_parent.ContainsKey(method))
                _parent[method] = method;
        }

        private void MarkBlocked(MethodDef method)
        {
            if (!IsInSet(method))
                return;

            EnsureNode(method);
            _blockedMethods.Add(method);
        }

        private MethodDef Find(MethodDef method)
        {
            var root = method;
            while (!ReferenceEquals(_parent[root], root))
                root = _parent[root];

            var current = method;
            while (!ReferenceEquals(current, root))
            {
                var next = _parent[current];
                _parent[current] = root;
                current = next;
            }

            return root;
        }

        private void Union(MethodDef a, MethodDef b)
        {
            if (!IsInSet(a) || !IsInSet(b))
                return;

            EnsureNode(a);
            EnsureNode(b);
            var rootA = Find(a);
            var rootB = Find(b);
            if (!ReferenceEquals(rootA, rootB))
                _parent[rootB] = rootA;
        }
    }

    private void AssignOverloadInductionMethodNames(IReadOnlyList<ModuleRenameScope> scopes)
    {
        var allCandidateMethods = new HashSet<MethodDef>();
        var allModules = new List<ModuleDef>(scopes.Count);
        var allTypeRenames = new Dictionary<TypeDef, string>();
        var allMethodRenames = new Dictionary<MethodDef, string>();
        var allFieldRenames = new Dictionary<FieldDef, string>();
        var allPropertyRenames = new Dictionary<PropertyDef, string>();
        var allEventRenames = new Dictionary<EventDef, string>();

        foreach (var scope in scopes)
        {
            allModules.Add(scope.Module);
            foreach (var (type, newName) in scope.TypeRenames)
                allTypeRenames[type] = newName;
            foreach (var (method, newName) in scope.MethodRenames)
                allMethodRenames[method] = newName;
            foreach (var (field, newName) in scope.FieldRenames)
                allFieldRenames[field] = newName;
            foreach (var (prop, newName) in scope.PropertyRenames)
                allPropertyRenames[prop] = newName;
            foreach (var (evt, newName) in scope.EventRenames)
                allEventRenames[evt] = newName;

            foreach (var (_, methods) in scope.OverloadMethodCandidates)
            {
                foreach (var method in methods)
                    allCandidateMethods.Add(method);
            }
        }

        if (allCandidateMethods.Count == 0)
            return;

        var derivedMap = new Dictionary<TypeDef, List<TypeDef>>();
        foreach (var module in allModules)
        {
            foreach (var type in module.GetTypes())
            {
                var baseDef = ResolveTypeInSet(type.BaseType, type.Module, allModules, resolveOutsideSet: true);
                if (baseDef is null)
                    continue;

                if (!derivedMap.TryGetValue(baseDef, out var derivedList))
                {
                    derivedList = new List<TypeDef>();
                    derivedMap[baseDef] = derivedList;
                }

                derivedList.Add(type);
            }
        }

        var pools = new Dictionary<(NamingMode Mode, bool UseXamlNames), List<string>>();

        foreach (var scope in scopes)
        {
            if (scope.OverloadMethodCandidates.Count == 0)
                continue;

            var poolKey = (scope.Mode, scope.UseXamlNames);
            if (!pools.TryGetValue(poolKey, out var pool))
            {
                pool = new List<string>();
                pools[poolKey] = pool;
            }

            foreach (var (type, methods) in scope.OverloadMethodCandidates)
            {
                var blocked = CollectBlockedOverloadNames(
                    type,
                    allModules,
                    derivedMap,
                    allCandidateMethods,
                    allTypeRenames,
                    allMethodRenames,
                    allFieldRenames,
                    allPropertyRenames,
                    allEventRenames);

                var nextSlotBySig = new Dictionary<string, int>(StringComparer.Ordinal);
                var usedNamesBySig = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

                foreach (var method in methods)
                {
                    var sigKey = BuildParameterSignatureKey(method);
                    var slot = nextSlotBySig.GetValueOrDefault(sigKey, 0);
                    if (!usedNamesBySig.TryGetValue(sigKey, out var usedForSig))
                    {
                        usedForSig = new HashSet<string>(StringComparer.Ordinal);
                        usedNamesBySig[sigKey] = usedForSig;
                    }

                    string chosen;
                    while (true)
                    {
                        while (slot >= pool.Count)
                            pool.Add(GenerateName($"__overload_{pool.Count}", scope.Mode, scope.UseXamlNames));

                        chosen = pool[slot];
                        slot++;

                        if (!blocked.Contains(chosen) && usedForSig.Add(chosen))
                            break;
                    }

                    nextSlotBySig[sigKey] = slot;
                    scope.MethodRenames[method] = chosen;
                    allMethodRenames[method] = chosen;
                    scope.Context.SymbolMap[MethodSymbolKey(type, method)] = chosen;
                }
            }
        }
    }

    private static HashSet<string> CollectBlockedOverloadNames(
        TypeDef type,
        IReadOnlyList<ModuleDef> allModules,
        IReadOnlyDictionary<TypeDef, List<TypeDef>> derivedMap,
        IReadOnlySet<MethodDef> overloadCandidateMethods,
        IReadOnlyDictionary<TypeDef, string> typeRenames,
        IReadOnlyDictionary<MethodDef, string> methodRenames,
        IReadOnlyDictionary<FieldDef, string> fieldRenames,
        IReadOnlyDictionary<PropertyDef, string> propertyRenames,
        IReadOnlyDictionary<EventDef, string> eventRenames)
    {
        var blocked = new HashSet<string>(StringComparer.Ordinal);

        // Avoid collisions with fields, properties, events, nested types, enclosing type name,
        // and any unrenamed/non-overload-induced methods on this type.
        blocked.Add(typeRenames.TryGetValue(type, out var selfTypeName) ? selfTypeName : type.Name?.String ?? "");

        foreach (var nested in type.NestedTypes)
            blocked.Add(typeRenames.TryGetValue(nested, out var nestedName) ? nestedName : nested.Name?.String ?? "");

        foreach (var field in type.Fields)
            blocked.Add(fieldRenames.TryGetValue(field, out var fieldName) ? fieldName : field.Name?.String ?? "");

        foreach (var property in type.Properties)
            blocked.Add(propertyRenames.TryGetValue(property, out var propName) ? propName : property.Name?.String ?? "");

        foreach (var evt in type.Events)
            blocked.Add(eventRenames.TryGetValue(evt, out var evtName) ? evtName : evt.Name?.String ?? "");

        void AddNonOverloadMethodNames(TypeDef targetType)
        {
            foreach (var m in targetType.Methods)
            {
                if (overloadCandidateMethods.Contains(m))
                    continue;
                blocked.Add(methodRenames.TryGetValue(m, out var renamed) ? renamed : m.Name?.String ?? "");
            }
        }

        AddNonOverloadMethodNames(type);

        // Ancestors (both in-set and resolvable external bases such as System.Object).
        var visitedAncestors = new HashSet<TypeDef> { type };
        for (var current = ResolveTypeInSet(type.BaseType, type.Module, allModules, resolveOutsideSet: true);
             current is not null && visitedAncestors.Add(current);
             current = ResolveTypeInSet(current.BaseType, current.Module, allModules, resolveOutsideSet: true))
        {
            AddNonOverloadMethodNames(current);
        }

        // Descendants across the module / closed set.
        if (derivedMap.TryGetValue(type, out var initialDerived))
        {
            var visitedDescendants = new HashSet<TypeDef> { type };
            var queue = new Queue<TypeDef>(initialDerived);
            while (queue.Count > 0)
            {
                var derived = queue.Dequeue();
                if (!visitedDescendants.Add(derived))
                    continue;

                AddNonOverloadMethodNames(derived);
                if (derivedMap.TryGetValue(derived, out var children))
                {
                    foreach (var child in children)
                        queue.Enqueue(child);
                }
            }
        }

        return blocked;
    }

    private static string BuildParameterSignatureKey(MethodDef method)
    {
        var sig = method.MethodSig;
        if (sig is null)
            return $"null:{method.MDToken.Raw}";

        var sb = new System.Text.StringBuilder();
        sb.Append('G').Append(sig.GenParamCount).Append('|').Append(sig.Params.Count).Append('(');
        for (var i = 0; i < sig.Params.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            AppendParameterTypeKey(sb, sig.Params[i]);
        }

        if (sig.ParamsAfterSentinel is { Count: > 0 } sentinelParams)
        {
            sb.Append(';');
            for (var i = 0; i < sentinelParams.Count; i++)
            {
                if (i > 0)
                    sb.Append(',');
                AppendParameterTypeKey(sb, sentinelParams[i]);
            }
        }

        sb.Append(')');
        return sb.ToString();
    }

    private static void AppendParameterTypeKey(System.Text.StringBuilder sb, TypeSig? sig)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
        {
            sb.Append('?');
            return;
        }

        switch (sig)
        {
            case ByRefSig byRef:
                sb.Append('&');
                AppendParameterTypeKey(sb, byRef.Next);
                break;

            case PtrSig ptr:
                sb.Append('*');
                AppendParameterTypeKey(sb, ptr.Next);
                break;

            case SZArraySig arr:
                AppendParameterTypeKey(sb, arr.Next);
                sb.Append("[]");
                break;

            case ArraySig md:
                AppendParameterTypeKey(sb, md.Next);
                sb.Append('[').Append(md.Rank).Append(']');
                break;

            case GenericVar gv:
                sb.Append('!').Append(gv.Number);
                break;

            case GenericMVar gmv:
                sb.Append("!!").Append(gmv.Number);
                break;

            case GenericInstSig gis:
                AppendParameterTypeKey(sb, gis.GenericType);
                sb.Append('<');
                for (var i = 0; i < gis.GenericArguments.Count; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    AppendParameterTypeKey(sb, gis.GenericArguments[i]);
                }
                sb.Append('>');
                break;

            case FnPtrSig fn:
                sb.Append("fn(");
                if (fn.MethodSig is { } fms)
                {
                    sb.Append('G').Append(fms.GenParamCount).Append(':');
                    AppendParameterTypeKey(sb, fms.RetType);
                    sb.Append('(');
                    for (var i = 0; i < fms.Params.Count; i++)
                    {
                        if (i > 0)
                            sb.Append(',');
                        AppendParameterTypeKey(sb, fms.Params[i]);
                    }
                    sb.Append(')');
                }
                sb.Append(')');
                break;

            case CorLibTypeSig cor:
                sb.Append("C:").Append((int)cor.ElementType);
                break;

            case ClassOrValueTypeSig cv:
            {
                var resolved = cv.TypeDefOrRef as TypeDef ?? cv.TypeDefOrRef?.ResolveTypeDef();
                if (resolved is not null)
                {
                    sb.Append("D:")
                      .Append(resolved.Module?.Name?.String ?? "")
                      .Append(':')
                      .Append(resolved.MDToken.Raw);
                }
                else
                {
                    sb.Append("R:").Append(cv.TypeDefOrRef?.FullName ?? cv.FullName);
                }
                break;
            }

            default:
                sb.Append(sig.FullName);
                break;
        }
    }

    private static readonly InclusionRules EmptyInclusions = new();

    private void ReserveExistingSymbols(IEnumerable<ModuleDef> modules)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            foreach (var type in module.GetTypes())
            {
                if (!string.IsNullOrEmpty(type.Namespace))
                    reserved.Add(type.Namespace.String);
                if (!string.IsNullOrEmpty(type.Name))
                    reserved.Add(type.Name.String);

                foreach (var gp in type.GenericParameters)
                {
                    if (!string.IsNullOrEmpty(gp.Name))
                        reserved.Add(gp.Name.String);
                }

                foreach (var method in type.Methods)
                {
                    foreach (var gp in method.GenericParameters)
                    {
                        if (!string.IsNullOrEmpty(gp.Name))
                            reserved.Add(gp.Name.String);
                    }

                    var name = method.Name.String;
                    if (string.IsNullOrEmpty(name))
                        continue;

                    reserved.Add(name);
                    if (name.StartsWith("get_", StringComparison.Ordinal) ||
                        name.StartsWith("set_", StringComparison.Ordinal) ||
                        name.StartsWith("add_", StringComparison.Ordinal))
                    {
                        if (name.Length > 4)
                            reserved.Add(name[4..]);
                    }
                    else if (name.StartsWith("raise_", StringComparison.Ordinal) && name.Length > 6)
                    {
                        reserved.Add(name[6..]);
                    }
                    else if (name.StartsWith("remove_", StringComparison.Ordinal) && name.Length > 7)
                    {
                        reserved.Add(name[7..]);
                    }
                }

                foreach (var field in type.Fields)
                {
                    if (!string.IsNullOrEmpty(field.Name))
                        reserved.Add(field.Name.String);
                }

                foreach (var property in type.Properties)
                {
                    if (!string.IsNullOrEmpty(property.Name))
                        reserved.Add(property.Name.String);
                }

                foreach (var evt in type.Events)
                {
                    if (!string.IsNullOrEmpty(evt.Name))
                        reserved.Add(evt.Name.String);
                }
            }
        }

        _nameGenerator.ReserveRange(reserved);
    }

    private void CollectPropertyRenames(
        TypeDef type,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        PipelineContext context,
        Dictionary<PropertyDef, string> propertyRenames,
        Dictionary<MethodDef, string> methodRenames,
        XamlPreservationKind xamlPreservation = XamlPreservationKind.None,
        XamlRewritePlan? rewritePlan = null,
        bool useXamlNames = false,
        FrameworkPreservationPlan? frameworkPlan = null,
        bool preserveFriendInternals = false)
    {
        HashSet<string>? blockedIndexerNames = null;
        Dictionary<string, string>? indexerNames = null;

        foreach (var property in type.Properties)
        {
            if (IsIndexer(property) &&
                !CanRenameProperty(property, settings, exclusions, inclusions, context.Warnings, xamlPreservation, context.Settings.RuntimeProfile, rewritePlan, frameworkPlan, preserveFriendInternals))
            {
                blockedIndexerNames ??= new HashSet<string>(StringComparer.Ordinal);
                blockedIndexerNames.Add(property.Name.String);
            }
        }

        foreach (var property in type.Properties)
        {
            if (!CanRenameProperty(property, settings, exclusions, inclusions, context.Warnings, xamlPreservation, context.Settings.RuntimeProfile, rewritePlan, frameworkPlan, preserveFriendInternals))
                continue;

            var originalName = property.Name.String;
            string newName;
            if (IsIndexer(property))
            {
                if (blockedIndexerNames != null &&
                    blockedIndexerNames.Contains(originalName) &&
                    HasDefaultMember(type, originalName))
                {
                    continue;
                }

                indexerNames ??= new Dictionary<string, string>(StringComparer.Ordinal);
                if (!indexerNames.TryGetValue(originalName, out newName!))
                {
                    newName = GenerateName(property.Name, settings.Mode, useXamlNames);
                    indexerNames[originalName] = newName;
                }
            }
            else
            {
                newName = GenerateName(property.Name, settings.Mode, useXamlNames);
            }

            propertyRenames[property] = newName;
            context.SymbolMap[$"Property:{type.FullName}.{property.Name}"] = newName;
            if (property.GetMethod != null)
                methodRenames[property.GetMethod] = "get_" + newName;
            if (property.SetMethod != null)
                methodRenames[property.SetMethod] = "set_" + newName;
            foreach (var other in property.OtherMethods)
            {
                if (!methodRenames.ContainsKey(other))
                    methodRenames[other] = GenerateName(other.Name, settings.Mode, useXamlNames);
            }
        }
    }

    private void CollectEventRenames(
        TypeDef type,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        PipelineContext context,
        Dictionary<EventDef, string> eventRenames,
        Dictionary<MethodDef, string> methodRenames,
        XamlPreservationKind xamlPreservation = XamlPreservationKind.None,
        XamlRewritePlan? rewritePlan = null,
        bool useXamlNames = false,
        FrameworkPreservationPlan? frameworkPlan = null,
        bool preserveFriendInternals = false)
    {
        foreach (var evt in type.Events)
        {
            if (!CanRenameEvent(evt, settings, exclusions, inclusions, context.Warnings, xamlPreservation, context.Settings.RuntimeProfile, rewritePlan, frameworkPlan, preserveFriendInternals))
                continue;

            var newName = GenerateName(evt.Name, settings.Mode, useXamlNames);
            eventRenames[evt] = newName;
            context.SymbolMap[$"Event:{type.FullName}.{evt.Name}"] = newName;
            if (evt.AddMethod != null)
                methodRenames[evt.AddMethod] = "add_" + newName;
            if (evt.RemoveMethod != null)
                methodRenames[evt.RemoveMethod] = "remove_" + newName;
            if (evt.InvokeMethod != null && !methodRenames.ContainsKey(evt.InvokeMethod))
                methodRenames[evt.InvokeMethod] = "raise_" + newName;
            foreach (var other in evt.OtherMethods)
            {
                if (!methodRenames.ContainsKey(other))
                    methodRenames[other] = GenerateName(other.Name, settings.Mode, useXamlNames);
            }
        }
    }

    private static bool IsRenamableInjectedHelper(PipelineContext context, TypeDef type) =>
        RuntimeInjection.IsInjectedHelper(context, type) &&
        RuntimeInjection.ShouldRename(context, type);

    private static HashSet<FieldDef> CollectReferencedFields(ModuleDef module)
    {
        var referenced = new HashSet<FieldDef>();
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.Operand is FieldDef field)
                    {
                        referenced.Add(field);
                    }
                    else if (instr.Operand is MemberRef mr && mr.IsFieldRef)
                    {
                        var resolved = mr.ResolveField();
                        if (resolved is not null && resolved.Module == module)
                        {
                            referenced.Add(resolved);
                        }
                        else
                        {
                            var decl = mr.DeclaringType is TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } }
                                ? generic.TypeDefOrRef
                                : mr.DeclaringType;
                            if (decl is TypeDef localType && localType.Module == module &&
                                localType.FindField(mr.Name) is { } localField)
                            {
                                referenced.Add(localField);
                            }
                        }
                    }
                }
            }
        }

        return referenced;
    }

    private static void StripUnusedLiteralFields(TypeDef type, HashSet<FieldDef> referencedFields)
    {
        for (var i = type.Fields.Count - 1; i >= 0; i--)
        {
            var field = type.Fields[i];
            if (field.IsLiteral && !field.HasCustomAttributes && !referencedFields.Contains(field))
            {
                field.Constant = null;
                type.Fields.RemoveAt(i);
            }
        }
    }

    private string GenerateName(string originalName, NamingMode mode, bool useXamlNames) =>
        useXamlNames ? _nameGenerator.GenerateForXaml(originalName, mode) : _nameGenerator.Generate(originalName, mode);

    private static bool HasXamlContent(IEnumerable<ModuleDef> modules)
    {
        foreach (var module in modules)
        {
            foreach (var resource in module.Resources)
            {
                if (resource is not EmbeddedResource embedded)
                    continue;
                var name = embedded.Name?.String;
                if (string.IsNullOrEmpty(name))
                    continue;
                if (name.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (HasXmlnsDefinitionAttribute(module.Assembly?.CustomAttributes) ||
                HasXmlnsDefinitionAttribute(module.CustomAttributes))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasXmlnsDefinitionAttribute(CustomAttributeCollection? attrs)
    {
        if (attrs is null)
            return false;
        foreach (var attr in attrs)
        {
            if (string.Equals(attr.TypeFullName, "System.Windows.Markup.XmlnsDefinitionAttribute", StringComparison.Ordinal) ||
                attr.TypeFullName.EndsWith(".XmlnsDefinitionAttribute", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static void AddFallbackPreservedNamespaces(
        ModuleDef module,
        XamlRewritePlan rewritePlan,
        HashSet<string> preservedNamespaces)
    {
        if (rewritePlan.FallbackPreservedTypes.Count == 0)
            return;

        foreach (var type in module.GetTypes())
        {
            if (!IsXamlReferencedType(type, rewritePlan.FallbackPreservedTypes))
                continue;

            var outer = type;
            while (outer.DeclaringType is not null)
                outer = outer.DeclaringType;

            if (!string.IsNullOrEmpty(outer.Namespace))
                preservedNamespaces.Add(outer.Namespace.String);
        }
    }

    private void AddPartiallyExcludedXamlNamespaces(
        ModuleDef module,
        ObfySettings moduleSettings,
        PipelineContext context,
        IReadOnlySet<string>? xamlReferencedTypes,
        IReadOnlySet<string>? closedSetBamlTypes,
        IReadOnlySet<string>? contextXamlTypes,
        IReadOnlySet<TypeDef>? preservedEnclosingTypes,
        XamlRewritePlan rewritePlan,
        HashSet<string> preservedNamespaces)
    {
        var settings = moduleSettings.SymbolRenaming;
        var ignoredWarnings = new List<string>();

        foreach (var type in module.GetTypes())
        {
            if (type.IsGlobalModuleType)
                continue;

            var isXamlRef =
                IsXamlReferencedType(type, xamlReferencedTypes) ||
                IsXamlReferencedType(type, closedSetBamlTypes) ||
                IsXamlReferencedType(type, rewritePlan.RewritableTypes) ||
                IsXamlReferencedType(type, rewritePlan.StaticallyBoundTypes) ||
                IsXamlReferencedType(type, rewritePlan.FallbackPreservedTypes);

            if (!isXamlRef)
                continue;

            var outer = type;
            while (outer.DeclaringType is not null)
                outer = outer.DeclaringType;

            if (string.IsNullOrEmpty(outer.Namespace))
                continue;

            var ns = outer.Namespace.String;
            if (!settings.RenameEntryPoint && module.EntryPoint?.DeclaringType == outer)
                continue;

            var xamlPreservation = GetXamlPreservation(
                type, xamlReferencedTypes, closedSetBamlTypes, contextXamlTypes, rewritePlan);
            var effectiveInclusions = IsRenamableInjectedHelper(context, type)
                ? EmptyInclusions
                : moduleSettings.Inclusions;

            var skippedOrPreserved =
                ShouldSkipType(type, context, moduleSettings.Exclusions, moduleSettings.Inclusions, ignoredWarnings) ||
                !CanRenameType(type, settings, effectiveInclusions, preservedEnclosingTypes, xamlPreservation);

            if (skippedOrPreserved)
                preservedNamespaces.Add(ns);
        }
    }

    private static bool IsInFallbackSet(TypeDef? type, XamlRewritePlan? rewritePlan)
    {
        if (rewritePlan is null || rewritePlan.FallbackPreservedTypes.Count == 0)
            return false;

        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (IsXamlReferencedType(current, rewritePlan.FallbackPreservedTypes))
                return true;
        }

        return false;
    }

    private static bool IsRewritableXamlType(TypeDef? type, XamlRewritePlan? rewritePlan) =>
        type is not null &&
        rewritePlan is not null &&
        IsXamlReferencedType(type, rewritePlan.RewritableTypes) &&
        !IsInFallbackSet(type, rewritePlan);

    private static bool IsStaticallyBoundXamlType(TypeDef? type, XamlRewritePlan? rewritePlan) =>
        type is not null &&
        rewritePlan is not null &&
        IsXamlReferencedType(type, rewritePlan.StaticallyBoundTypes) &&
        !IsInFallbackSet(type, rewritePlan);

    private sealed class XamlMetadataSnapshot
    {
        public Dictionary<TypeDef, string> OriginalTypeFullNames { get; } = [];
        public Dictionary<PropertyDef, string> OriginalPropertyNames { get; } = [];
        public Dictionary<EventDef, string> OriginalEventNames { get; } = [];
        public Dictionary<MethodDef, string> OriginalMethodNames { get; } = [];
        public Dictionary<FieldDef, string> OriginalFieldNames { get; } = [];
        public XamlRenameMap Map { get; } = new();
    }

    private static XamlMetadataSnapshot SnapshotXamlMetadata(IReadOnlyList<ModuleDef> modules)
    {
        var snapshot = new XamlMetadataSnapshot();

        foreach (var module in modules)
        {
            foreach (var type in module.GetTypes())
            {
                snapshot.OriginalTypeFullNames[type] = RuntimeFullName(type);
                foreach (var prop in type.Properties)
                    snapshot.OriginalPropertyNames[prop] = prop.Name.String;
                foreach (var evt in type.Events)
                    snapshot.OriginalEventNames[evt] = evt.Name.String;
                foreach (var method in type.Methods)
                    snapshot.OriginalMethodNames[method] = method.Name.String;
                foreach (var field in type.Fields)
                    snapshot.OriginalFieldNames[field] = field.Name.String;
            }
        }

        foreach (var module in modules)
        {
            var asmName = module.Assembly?.Name?.String ?? string.Empty;
            foreach (var type in module.GetTypes())
            {
                var oldTypeFullName = snapshot.OriginalTypeFullNames[type];
                if (type.BaseType is not null)
                {
                    var baseDef = ResolveTypeInSet(type.BaseType, module, modules, resolveOutsideSet: true);
                    if (baseDef is not null)
                    {
                        var baseAsm = baseDef.Module?.Assembly?.Name?.String ?? string.Empty;
                        var baseFullName = snapshot.OriginalTypeFullNames.TryGetValue(baseDef, out var origBase)
                            ? origBase
                            : XamlRenameMap.NormalizeRuntimeFullName(baseDef.FullName);
                        snapshot.Map.BaseTypeLookup[(asmName, oldTypeFullName)] = (baseAsm, baseFullName);
                    }
                }

                foreach (var prop in type.Properties)
                {
                    var retSig = prop.PropertySig?.RetType?.RemovePinnedAndModifiers();
                    if (retSig is not ClassOrValueTypeSig cv)
                        continue;

                    var propTypeDef = ResolveTypeInSet(cv.TypeDefOrRef, module, modules, resolveOutsideSet: true);
                    if (propTypeDef is null)
                        continue;

                    var propTypeAsm = propTypeDef.Module?.Assembly?.Name?.String ?? string.Empty;
                    var propTypeFullName = snapshot.OriginalTypeFullNames.TryGetValue(propTypeDef, out var origPropType)
                        ? origPropType
                        : XamlRenameMap.NormalizeRuntimeFullName(propTypeDef.FullName);
                    snapshot.Map.PropertyTypeLookup[(asmName, oldTypeFullName, snapshot.OriginalPropertyNames[prop])] = (propTypeAsm, propTypeFullName);
                }
            }
        }

        return snapshot;
    }

    private static void PopulateXamlRenameMap(
        ModuleDef module,
        Dictionary<string, List<TypeDef>> namespaceTargets,
        Dictionary<string, string> namespaceRenames,
        Dictionary<MethodDef, string> methodRenames,
        Dictionary<FieldDef, string> fieldRenames,
        Dictionary<PropertyDef, string> propertyRenames,
        Dictionary<EventDef, string> eventRenames,
        XamlMetadataSnapshot snapshot)
    {
        var asmName = module.Assembly?.Name?.String ?? string.Empty;
        var map = snapshot.Map;

        foreach (var type in module.GetTypes())
        {
            if (!snapshot.OriginalTypeFullNames.TryGetValue(type, out var oldFullName))
                continue;
            var newFullName = RuntimeFullName(type);
            if (!string.Equals(oldFullName, newFullName, StringComparison.Ordinal))
                map.TypeRenames[(asmName, oldFullName)] = newFullName;
        }

        foreach (var (originalNs, targets) in namespaceTargets)
        {
            if (targets.Count > 0 && namespaceRenames.TryGetValue(originalNs, out var newNs))
                map.NamespaceRenames[(asmName, originalNs)] = newNs;
        }

        foreach (var (prop, newName) in propertyRenames)
        {
            if (prop.DeclaringType is not null &&
                snapshot.OriginalTypeFullNames.TryGetValue(prop.DeclaringType, out var oldOwner) &&
                snapshot.OriginalPropertyNames.TryGetValue(prop, out var oldProp))
            {
                map.PropertyRenames[(asmName, oldOwner, oldProp)] = newName;
            }
        }

        foreach (var (evt, newName) in eventRenames)
        {
            if (evt.DeclaringType is not null &&
                snapshot.OriginalTypeFullNames.TryGetValue(evt.DeclaringType, out var oldOwner) &&
                snapshot.OriginalEventNames.TryGetValue(evt, out var oldEvt))
            {
                map.EventRenames[(asmName, oldOwner, oldEvt)] = newName;
            }
        }

        foreach (var (method, newName) in methodRenames)
        {
            if (method.DeclaringType is not null &&
                snapshot.OriginalTypeFullNames.TryGetValue(method.DeclaringType, out var oldOwner) &&
                snapshot.OriginalMethodNames.TryGetValue(method, out var oldMethod))
            {
                map.MethodRenames[(asmName, oldOwner, oldMethod)] = newName;
            }
        }

        foreach (var (field, newName) in fieldRenames)
        {
            if (field.DeclaringType is not null &&
                snapshot.OriginalTypeFullNames.TryGetValue(field.DeclaringType, out var oldOwner) &&
                snapshot.OriginalFieldNames.TryGetValue(field, out var oldField))
            {
                map.FieldRenames[(asmName, oldOwner, oldField)] = newName;
            }
        }
    }

    private static void ApplyXamlRewrites(
        ModuleDef module,
        PipelineContext context,
        XamlMetadataSnapshot snapshot,
        XamlRewritePlan rewritePlan)
    {
        XamlIlStringSync.RewriteIlPropertyAndEventStrings(
            module,
            snapshot.Map,
            snapshot.OriginalTypeFullNames,
            snapshot.OriginalPropertyNames);
        XamlResourceRewriter.RewriteGResources(
            module,
            snapshot.Map,
            context.Warnings,
            rewritePlan,
            stripDebugInfo: context.Settings.Metadata.RemoveDebugInfo);
        XamlResourceRewriter.RewriteEmbeddedXamlResources(module, snapshot.Map, context.Warnings, rewritePlan);
        XamlResourceRewriter.RewriteXmlnsDefinitionAttributes(module, snapshot.Map);
    }

    private enum XamlPreservationKind
    {
        None = 0,
        ContextHint = 1,
        BamlOrConnector = 2
    }

    private static XamlPreservationKind GetXamlPreservation(
        TypeDef type,
        IReadOnlySet<string>? xamlReferencedTypes,
        IReadOnlySet<string>? closedSetBamlTypes,
        IReadOnlySet<string>? contextXamlTypes,
        XamlRewritePlan? rewritePlan = null)
    {
        var kind = XamlPreservationKind.None;
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (rewritePlan is not null)
            {
                if (IsXamlReferencedType(current, rewritePlan.FallbackPreservedTypes))
                    return XamlPreservationKind.BamlOrConnector;

                var isRewritable = IsXamlReferencedType(current, rewritePlan.RewritableTypes);
                if (!isRewritable &&
                    (IsXamlReferencedType(current, xamlReferencedTypes) ||
                     IsXamlReferencedType(current, closedSetBamlTypes)))
                {
                    return XamlPreservationKind.BamlOrConnector;
                }

                if (!isRewritable && IsXamlReferencedType(current, contextXamlTypes))
                    kind = XamlPreservationKind.ContextHint;

                continue;
            }

            if (IsXamlReferencedType(current, xamlReferencedTypes) ||
                IsXamlReferencedType(current, closedSetBamlTypes))
            {
                return XamlPreservationKind.BamlOrConnector;
            }

            if (IsXamlReferencedType(current, contextXamlTypes))
                kind = XamlPreservationKind.ContextHint;
        }

        return kind;
    }

    private void CollectGenericParameterRenames(
        TypeDef type,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        IReadOnlySet<TypeDef>? preservedEnclosingTypes,
        XamlPreservationKind xamlPreservation,
        IReadOnlySet<string>? xamlReferencedTypes,
        IReadOnlySet<string>? closedSetBamlTypes,
        IReadOnlySet<string>? contextXamlTypes,
        ICollection<string> warnings,
        Dictionary<GenericParam, string> genericParamRenames,
        RuntimeProfile runtimeProfile = RuntimeProfile.Default,
        XamlRewritePlan? rewritePlan = null,
        bool useXamlNames = false,
        bool preserveFriendInternals = false)
    {
        if ((settings.RenameTypes || settings.RenameParameters) &&
            type.HasGenericParameters &&
            CanRenameTypeGenericParameters(type, settings, inclusions, preservedEnclosingTypes, xamlPreservation, preserveFriendInternals))
        {
            var preservedInheritedCount = CountPreservedInheritedGenericParams(
                type,
                settings,
                inclusions,
                preservedEnclosingTypes,
                xamlReferencedTypes,
                closedSetBamlTypes,
                contextXamlTypes,
                rewritePlan);

            foreach (var gp in type.GenericParameters)
            {
                if (gp.Number < preservedInheritedCount || string.IsNullOrEmpty(gp.Name))
                    continue;

                var inheritedName = TryFindInheritedGenericParamRename(type, gp, genericParamRenames);
                genericParamRenames[gp] = inheritedName ?? GenerateName(gp.Name, settings.Mode, useXamlNames);
            }
        }

        if (settings.RenameMethods || settings.RenameParameters)
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasGenericParameters)
                    continue;

                if (!CanRenameMethodGenericParameters(method, settings, exclusions, inclusions, warnings, xamlPreservation, runtimeProfile, rewritePlan, preserveFriendInternals))
                    continue;

                foreach (var gp in method.GenericParameters)
                {
                    if (!string.IsNullOrEmpty(gp.Name))
                        genericParamRenames[gp] = GenerateName(gp.Name, settings.Mode, useXamlNames);
                }
            }
        }
    }

    private static string? TryFindInheritedGenericParamRename(
        TypeDef type,
        GenericParam gp,
        IReadOnlyDictionary<GenericParam, string> genericParamRenames)
    {
        for (var enclosing = type.DeclaringType; enclosing != null; enclosing = enclosing.DeclaringType)
        {
            if (!enclosing.HasGenericParameters)
                continue;

            foreach (var encGp in enclosing.GenericParameters)
            {
                if (encGp.Number == gp.Number && genericParamRenames.TryGetValue(encGp, out var inheritedName))
                    return inheritedName;
            }
        }

        return null;
    }

    private static int CountPreservedInheritedGenericParams(
        TypeDef type,
        SymbolRenamingSettings settings,
        InclusionRules inclusions,
        IReadOnlySet<TypeDef>? preservedEnclosingTypes,
        IReadOnlySet<string>? xamlReferencedTypes,
        IReadOnlySet<string>? closedSetBamlTypes,
        IReadOnlySet<string>? contextXamlTypes,
        XamlRewritePlan? rewritePlan = null)
    {
        for (var enclosing = type.DeclaringType; enclosing != null; enclosing = enclosing.DeclaringType)
        {
            if (!enclosing.HasGenericParameters)
                continue;

            var encXaml = GetXamlPreservation(enclosing, xamlReferencedTypes, closedSetBamlTypes, contextXamlTypes, rewritePlan);
            if (!CanRenameTypeGenericParameters(enclosing, settings, inclusions, preservedEnclosingTypes, encXaml))
                return enclosing.GenericParameters.Count;
        }

        return 0;
    }

    private static bool CanRenameTypeGenericParameters(
        TypeDef type,
        SymbolRenamingSettings settings,
        InclusionRules inclusions,
        IReadOnlySet<TypeDef>? preservedEnclosingTypes,
        XamlPreservationKind xamlPreservation,
        bool preserveFriendInternals = false)
    {
        if (xamlPreservation != XamlPreservationKind.None)
            return false;

        if (preservedEnclosingTypes is not null && preservedEnclosingTypes.Contains(type))
            return false;

        if (settings.PreservePublicApi && IsExternallyVisible(type))
            return false;

        if (preserveFriendInternals && InternalsVisibleToClosure.IsFriendVisible(type))
            return false;

        if (type.IsImport || type.IsRuntimeSpecialName || type.IsSpecialName)
            return false;

        if (ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Renaming))
            return false;

        if (inclusions.HasAny && !TypeMatchedInclusions(type, inclusions))
            return false;

        return true;
    }

    private bool CanRenameMethodGenericParameters(
        MethodDef method,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings,
        XamlPreservationKind xamlPreservation,
        RuntimeProfile runtimeProfile = RuntimeProfile.Default,
        XamlRewritePlan? rewritePlan = null,
        bool preserveFriendInternals = false)
    {
        if (method.IsConstructor || method.IsStaticConstructor)
            return false;

        if (!settings.RenameEntryPoint && method.DeclaringType.Module.EntryPoint == method)
            return false;

        if (settings.PreservePublicApi && IsExternallyVisible(method))
            return false;

        if (preserveFriendInternals && InternalsVisibleToClosure.IsFriendVisible(method))
            return false;

        if (method.IsRuntimeSpecialName || method.IsSpecialName)
            return false;

        if (ObfuscatorHelpers.MethodMatchesExclusion(method, exclusions))
            return false;

        if (IsMemberProtected(method, exclusions, warnings))
            return false;

        if (PlatformExclusions.ShouldPreserveMemberNameForProfile(method, runtimeProfile))
            return false;

        if (!ObfuscationAttributeRules.MatchesInclusions(method.DeclaringType, method, inclusions))
            return false;

        if (IsMethodPreservedForXaml(method, settings, xamlPreservation, rewritePlan))
            return false;

        return true;
    }

    private static bool ShouldSkipType(
        TypeDef type,
        PipelineContext context,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings)
    {
        if (!RuntimeInjection.ShouldRename(context, type))
            return true;

        if (type.IsGlobalModuleType)
            return true;

        var isRenamableInjectedHelper = IsRenamableInjectedHelper(context, type);

        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (PlatformExclusions.ShouldPreserveTypeNameForProfile(current, context.Settings.RuntimeProfile))
                return true;

            if (exclusions.Namespaces.Any(n => MatchesPattern(current.Namespace, n)))
                return true;

            if (exclusions.Types.Any(t => ObfuscatorHelpers.MatchesTypePattern(current, t)))
                return true;

            if (ObfuscatorHelpers.HasExcludedAttribute(current, exclusions))
                return true;

            if (ObfuscatorHelpers.IsComVisibleTrue(current) || current.IsImport)
                return true;
        }

        if (ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Renaming, warnings) &&
            ObfuscationAttributeRules.ApplyToMembers(type, ObfuscationFeature.Renaming))
            return true;

        if (MemberRuleEvaluator.MatchesAnyRule(type, exclusions.Rules, ObfuscationFeature.Renaming))
            return true;

        if (!isRenamableInjectedHelper && !ObfuscationAttributeRules.TypeMayContainInclusions(type, inclusions, ObfuscationFeature.Renaming))
            return true;

        return false;
    }

    private static HashSet<TypeDef>? CollectPreservedEnclosingTypes(
        ModuleDef module,
        ExclusionRules exclusions,
        IReadOnlySet<string>? xamlReferencedTypes,
        IReadOnlySet<string>? closedSetBamlTypes,
        IReadOnlySet<string>? contextXamlTypes = null,
        XamlRewritePlan? rewritePlan = null,
        FrameworkPreservationPlan? frameworkPlan = null)
    {
        var hasFullNameExclusions = exclusions.Types.Any(ObfuscatorHelpers.HasFullNameSeparator);
        var hasModuleXaml = xamlReferencedTypes is { Count: > 0 };
        var hasClosedSetBaml = closedSetBamlTypes is { Count: > 0 };
        var hasContextXaml = contextXamlTypes is { Count: > 0 };
        var hasFallbackXaml = rewritePlan is { FallbackPreservedTypes.Count: > 0 };
        var hasFrameworkPreserved = frameworkPlan is { PreservedTypes.Count: > 0 };

        if (!hasFullNameExclusions && !hasModuleXaml && !hasClosedSetBaml && !hasContextXaml && !hasFallbackXaml && !hasFrameworkPreserved)
            return null;

        HashSet<TypeDef>? preserved = null;
        foreach (var type in module.GetTypes())
        {
            if (type.DeclaringType is null)
                continue;

            var isRewritable = IsRewritableXamlType(type, rewritePlan);
            var matched =
                (hasFrameworkPreserved && frameworkPlan!.ShouldPreserveType(type)) ||
                (hasFallbackXaml && IsXamlReferencedType(type, rewritePlan!.FallbackPreservedTypes)) ||
                (!isRewritable && hasModuleXaml && IsXamlReferencedType(type, xamlReferencedTypes)) ||
                (!isRewritable && hasClosedSetBaml && IsXamlReferencedType(type, closedSetBamlTypes)) ||
                (!isRewritable && hasContextXaml && IsXamlReferencedType(type, contextXamlTypes)) ||
                (hasFullNameExclusions && exclusions.Types.Any(t =>
                    ObfuscatorHelpers.HasFullNameSeparator(t) &&
                    ObfuscatorHelpers.MatchesTypePattern(type, t)));

            if (!matched)
                continue;

            preserved ??= new HashSet<TypeDef>();
            for (var enclosing = type.DeclaringType; enclosing != null; enclosing = enclosing.DeclaringType)
                preserved.Add(enclosing);
        }

        return preserved;
    }

    private static bool IsXamlReferencedType(TypeDef type, IReadOnlySet<string>? xamlTypes)
    {
        if (xamlTypes is null || xamlTypes.Count == 0)
            return false;

        var fullName = type.FullName;
        if (xamlTypes.Contains(fullName))
            return true;

        if (fullName.IndexOf('/') >= 0)
        {
            if (xamlTypes.Contains(fullName.Replace('/', '.')) ||
                xamlTypes.Contains(fullName.Replace('/', '+')))
            {
                return true;
            }
        }

        return false;
    }

    private bool CanRenameType(
        TypeDef type,
        SymbolRenamingSettings settings,
        InclusionRules inclusions,
        IReadOnlySet<TypeDef>? preservedEnclosingTypes = null,
        XamlPreservationKind xamlPreservation = XamlPreservationKind.None,
        FrameworkPreservationPlan? frameworkPlan = null,
        bool preserveFriendInternals = false)
    {
        if (xamlPreservation != XamlPreservationKind.None)
            return false;

        if (frameworkPlan?.ShouldPreserveType(type) == true)
            return false;

        if (preservedEnclosingTypes is not null && preservedEnclosingTypes.Contains(type))
            return false;

        if (!settings.RenameEntryPoint && type.Module.EntryPoint?.DeclaringType == type)
            return false;

        if (settings.PreservePublicApi && IsExternallyVisible(type))
            return false;

        if (preserveFriendInternals && InternalsVisibleToClosure.IsFriendVisible(type))
            return false;

        if (type.IsImport)
            return false;

        if (type.IsRuntimeSpecialName || type.IsSpecialName)
            return false;

        if (ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Renaming))
            return false;

        if (inclusions.HasAny && !TypeMatchedInclusions(type, inclusions))
            return false;

        return true;
    }

    private bool CanRenameMethod(
        MethodDef method,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings,
        XamlPreservationKind xamlPreservation = XamlPreservationKind.None,
        VirtualSlotGraph? virtualGraph = null,
        RuntimeProfile runtimeProfile = RuntimeProfile.Default,
        XamlRewritePlan? rewritePlan = null,
        AttachedMemberPreservations? attachedPreservations = null,
        FrameworkPreservationPlan? frameworkPlan = null,
        bool preserveFriendInternals = false)
    {
        if (attachedPreservations is not null && attachedPreservations.Contains(method))
            return false;

        if (frameworkPlan?.ShouldPreserveMethod(method) == true)
            return false;

        if (method.IsConstructor || method.IsStaticConstructor)
            return false;

        if (!settings.RenameEntryPoint && method.DeclaringType.Module.EntryPoint == method)
            return false;

        if (settings.PreservePublicApi && IsExternallyVisible(method))
            return false;

        if (preserveFriendInternals && InternalsVisibleToClosure.IsFriendVisible(method))
            return false;

        if (method.IsRuntimeSpecialName || method.IsSpecialName)
            return false;

        if (ObfuscatorHelpers.MethodMatchesExclusion(method, exclusions))
            return false;

        if (IsMemberProtected(method, exclusions, warnings))
            return false;

        if (PlatformExclusions.ShouldPreserveMemberNameForProfile(method, runtimeProfile))
            return false;

        if (!ObfuscationAttributeRules.MatchesInclusions(method.DeclaringType, method, inclusions))
            return false;

        if (IsMethodPreservedForXaml(method, settings, xamlPreservation, rewritePlan))
            return false;

        if (virtualGraph is not null && virtualGraph.Contains(method))
            return false;

        if (method.HasOverrides)
            return false;

        if (ImplementsInterface(method))
            return false;

        if (TakesPartInVirtualDispatch(method))
            return false;

        return true;
    }

    /// <summary>
    /// A virtual method is matched by name and signature against its base type's slot (or an
    /// interface method), and the base may live in another assembly, so renaming only one side
    /// turns an override into a new vtable slot and dispatch through the base reaches the wrong
    /// code (or the type fails to load). Structs and sealed classes are not exempt: their
    /// overrides (<c>ToString</c>, <c>Finalize</c>, ...), implicit interface implementations
    /// (including generic and inherited interfaces) and the runtime-implemented delegate
    /// <c>Invoke</c> all rely on the original name. <c>internal</c> and <c>private protected</c>
    /// virtuals are covered too: the override is renamed independently of its base otherwise.
    /// </summary>
    private static bool TakesPartInVirtualDispatch(MethodDef method) => method.IsVirtual;

    private static bool ImplementsInterface(MethodDef method)
    {
        var declaringType = method.DeclaringType;
        if (declaringType is null || declaringType.Interfaces.Count == 0 || method.MethodSig is null)
            return false;

        var queue = new Queue<(ITypeDefOrRef Interface, IList<TypeSig>? ParentArguments)>();
        foreach (var iface in declaringType.Interfaces)
        {
            if (iface.Interface is not null)
                queue.Enqueue((iface.Interface, null));
        }

        var comparer = new SigComparer();
        var visited = new HashSet<(TypeDef Type, IList<TypeSig>? Arguments)>(
            ObfuscatorHelpers.InterfaceInstantiationComparer.Instance);

        while (queue.Count > 0)
        {
            var (ifaceRef, parentArgs) = queue.Dequeue();
            var resolved = ifaceRef.ResolveTypeDef();
            if (resolved is null)
                continue;

            IList<TypeSig>? typeArgs = null;
            if (ifaceRef is TypeSpec { TypeSig: GenericInstSig instantiation })
            {
                typeArgs = parentArgs is null
                    ? instantiation.GenericArguments
                    : instantiation.GenericArguments.Select(a => Substitute(a, parentArgs)!).ToList();
            }

            if (!visited.Add((resolved, typeArgs)))
                continue;

            foreach (var candidate in resolved.Methods)
            {
                if (candidate.Name != method.Name || candidate.MethodSig is null)
                    continue;

                var candidateSig = typeArgs is null
                    ? candidate.MethodSig
                    : Substitute(candidate.MethodSig, typeArgs);
                if (comparer.Equals(candidateSig, method.MethodSig))
                    return true;
            }

            foreach (var baseIface in resolved.Interfaces)
            {
                if (baseIface.Interface is not null)
                    queue.Enqueue((baseIface.Interface, typeArgs));
            }
        }

        return false;
    }

    private static bool IsMemberProtected(IMemberDef member, ExclusionRules exclusions, ICollection<string> warnings) =>
        ObfuscatorHelpers.HasExcludedAttribute(member, exclusions) ||
        ObfuscatorHelpers.IsComVisibleTrue(member) ||
        ObfuscationAttributeRules.IsExcluded(member, ObfuscationFeature.Renaming, warnings) ||
        MemberRuleEvaluator.MatchesAnyRule(member, exclusions.Rules, ObfuscationFeature.Renaming);

    private static bool TypeMatchedInclusions(TypeDef type, InclusionRules inclusions) =>
        ObfuscationAttributeRules.MatchesInclusions(type, null, inclusions, ObfuscationFeature.Renaming);

    private static bool IsMethodPreservedForXaml(
        MethodDef method,
        SymbolRenamingSettings settings,
        XamlPreservationKind xamlPreservation,
        XamlRewritePlan? rewritePlan = null)
    {
        if (IsRewritableXamlType(method.DeclaringType, rewritePlan))
            return false;

        return xamlPreservation switch
        {
            XamlPreservationKind.BamlOrConnector => true,
            XamlPreservationKind.ContextHint => !method.IsPrivate || IsLikelyXamlEventHandler(method),
            _ => settings.PreserveXaml &&
                 IsLikelyXamlEventHandler(method) &&
                 ObfuscatorHelpers.LooksLikeXamlBindable(method.DeclaringType)
        };
    }

    private static bool IsLikelyXamlEventHandler(MethodDef method)
    {
        var sig = method.MethodSig;
        if (sig is null || sig.Params.Count != 2 || sig.RetType.RemovePinnedAndModifiers()?.ElementType != ElementType.Void)
            return false;

        var first = sig.Params[0].RemovePinnedAndModifiers()?.FullName;
        if (!string.Equals(first, "System.Object", StringComparison.Ordinal))
            return false;

        var second = sig.Params[1].RemovePinnedAndModifiers()?.FullName;
        return second is not null &&
               (string.Equals(second, "System.EventArgs", StringComparison.Ordinal) ||
                second.EndsWith("EventArgs", StringComparison.Ordinal));
    }

    private bool CanRenameEvent(
        EventDef evt,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings,
        XamlPreservationKind xamlPreservation = XamlPreservationKind.None,
        RuntimeProfile runtimeProfile = RuntimeProfile.Default,
        XamlRewritePlan? rewritePlan = null,
        FrameworkPreservationPlan? frameworkPlan = null,
        bool preserveFriendInternals = false)
    {
        if (frameworkPlan?.ShouldPreserveEvent(evt) == true)
            return false;
        if (settings.PreservePublicApi && (IsExternallyVisible(evt.AddMethod) || IsExternallyVisible(evt.RemoveMethod)))
            return false;
        if (preserveFriendInternals &&
            (InternalsVisibleToClosure.IsFriendVisible(evt.AddMethod) || InternalsVisibleToClosure.IsFriendVisible(evt.RemoveMethod)))
            return false;

        if (evt.IsSpecialName || evt.IsRuntimeSpecialName)
            return false;

        if (IsMemberProtected(evt, exclusions, warnings))
            return false;

        if (PlatformExclusions.ShouldPreserveMemberNameForProfile(evt, runtimeProfile))
            return false;

        if (inclusions.HasAny && !TypeMatchedInclusions(evt.DeclaringType, inclusions))
            return false;

        if (!IsRewritableXamlType(evt.DeclaringType, rewritePlan) &&
            xamlPreservation != XamlPreservationKind.None &&
            ((evt.AddMethod is { IsPrivate: false }) || (evt.RemoveMethod is { IsPrivate: false })))
        {
            return false;
        }

        if (!AllAccessorsRenamable(EventAccessors(evt), settings, exclusions, inclusions, warnings, runtimeProfile))
            return false;

        return true;
    }

    private bool CanRenameField(
        FieldDef field,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings,
        XamlPreservationKind xamlPreservation = XamlPreservationKind.None,
        RuntimeProfile runtimeProfile = RuntimeProfile.Default,
        XamlRewritePlan? rewritePlan = null,
        AttachedMemberPreservations? attachedPreservations = null,
        bool isRenamableInjectedHelper = false,
        FrameworkPreservationPlan? frameworkPlan = null,
        bool preserveFriendInternals = false)
    {
        if (attachedPreservations is not null && attachedPreservations.Contains(field))
            return false;

        if (frameworkPlan?.ShouldPreserveField(field) == true)
            return false;

        if (!isRenamableInjectedHelper && settings.PreservePublicApi && IsExternallyVisible(field))
            return false;

        if (!isRenamableInjectedHelper && preserveFriendInternals && InternalsVisibleToClosure.IsFriendVisible(field))
            return false;

        if (!IsRewritableXamlType(field.DeclaringType, rewritePlan) &&
            xamlPreservation != XamlPreservationKind.None &&
            !field.IsPrivate)
            return false;

        if (field.IsRuntimeSpecialName || field.IsSpecialName)
            return false;

        if (field.IsLiteral && !(isRenamableInjectedHelper && field.DeclaringType?.IsEnum == true && field.Name != "value__"))
            return false;

        if (IsMemberProtected(field, exclusions, warnings))
            return false;

        if (PlatformExclusions.ShouldPreserveMemberNameForProfile(field, runtimeProfile))
            return false;

        if (inclusions.HasAny && !TypeMatchedInclusions(field.DeclaringType, inclusions))
            return false;

        return true;
    }

    private bool CanRenameProperty(
        PropertyDef property,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings,
        XamlPreservationKind xamlPreservation = XamlPreservationKind.None,
        RuntimeProfile runtimeProfile = RuntimeProfile.Default,
        XamlRewritePlan? rewritePlan = null,
        FrameworkPreservationPlan? frameworkPlan = null,
        bool preserveFriendInternals = false)
    {
        if (frameworkPlan?.ShouldPreserveProperty(property) == true)
            return false;
        var isPublic = (property.GetMethod?.IsPublic ?? false) || (property.SetMethod?.IsPublic ?? false);
        var isExternallyVisible = IsExternallyVisible(property.GetMethod) || IsExternallyVisible(property.SetMethod);

        if (settings.PreservePublicApi && isExternallyVisible)
            return false;

        if (preserveFriendInternals &&
            (InternalsVisibleToClosure.IsFriendVisible(property.GetMethod) || InternalsVisibleToClosure.IsFriendVisible(property.SetMethod)))
            return false;

        if (property.IsRuntimeSpecialName)
            return false;

        // Indexers are special-name, but the default-member string is their name.
        // Other special-name properties stay put.
        if (property.IsSpecialName && !IsIndexer(property))
            return false;

        if (IsMemberProtected(property, exclusions, warnings))
            return false;

        if (PlatformExclusions.ShouldPreserveMemberNameForProfile(property, runtimeProfile))
            return false;

        if (inclusions.HasAny && !TypeMatchedInclusions(property.DeclaringType, inclusions))
            return false;

        if (rewritePlan is not null && rewritePlan.PreservedUnresolvedBindingPaths.Contains(property.Name.String))
            return false;

        var isRewritableOrBound =
            IsRewritableXamlType(property.DeclaringType, rewritePlan) ||
            IsStaticallyBoundXamlType(property.DeclaringType, rewritePlan);

        if (!isRewritableOrBound)
        {
            if (xamlPreservation != XamlPreservationKind.None &&
                ((property.GetMethod is { IsPrivate: false }) || (property.SetMethod is { IsPrivate: false })))
            {
                return false;
            }

            if (settings.PreserveXaml && isPublic &&
                !(property.GetMethod?.IsStatic ?? false) &&
                ObfuscatorHelpers.LooksLikeXamlBindable(property.DeclaringType))
                return false;
        }

        if (!AllAccessorsRenamable(PropertyAccessors(property), settings, exclusions, inclusions, warnings, runtimeProfile))
            return false;

        return true;
    }

    private static bool IsIndexer(PropertyDef property) =>
        property.PropertySig?.Params.Count > 0;

    private static IEnumerable<MethodDef> PropertyAccessors(PropertyDef property)
    {
        if (property.GetMethod != null)
            yield return property.GetMethod;
        if (property.SetMethod != null)
            yield return property.SetMethod;
        foreach (var other in property.OtherMethods)
            yield return other;
    }

    private static IEnumerable<MethodDef> EventAccessors(EventDef evt)
    {
        if (evt.AddMethod != null)
            yield return evt.AddMethod;
        if (evt.RemoveMethod != null)
            yield return evt.RemoveMethod;
        if (evt.InvokeMethod != null)
            yield return evt.InvokeMethod;
        foreach (var other in evt.OtherMethods)
            yield return other;
    }

    private bool AllAccessorsRenamable(
        IEnumerable<MethodDef> accessors,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings,
        RuntimeProfile runtimeProfile)
    {
        foreach (var accessor in accessors)
        {
            if (!CanRenameAccessor(accessor, settings, exclusions, inclusions, warnings, runtimeProfile))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Same visibility, override, interface, and exclusion rules as <see cref="CanRenameMethod"/>,
    /// except special-name is ignored because property and event accessors always carry it.
    /// </summary>
    private bool CanRenameAccessor(
        MethodDef method,
        SymbolRenamingSettings settings,
        ExclusionRules exclusions,
        InclusionRules inclusions,
        ICollection<string> warnings,
        RuntimeProfile runtimeProfile)
    {
        if (method.IsConstructor || method.IsStaticConstructor)
            return false;

        if (!settings.RenameEntryPoint && method.DeclaringType.Module.EntryPoint == method)
            return false;

        if (settings.PreservePublicApi && IsExternallyVisible(method))
            return false;

        if (ObfuscatorHelpers.MethodMatchesExclusion(method, exclusions))
            return false;

        if (IsMemberProtected(method, exclusions, warnings))
            return false;

        if (PlatformExclusions.ShouldPreserveMemberNameForProfile(method, runtimeProfile))
            return false;

        if (!ObfuscationAttributeRules.MatchesInclusions(method.DeclaringType, method, inclusions))
            return false;

        if (method.HasOverrides)
            return false;

        if (ImplementsInterface(method))
            return false;

        if (TakesPartInVirtualDispatch(method))
            return false;

        return true;
    }

    private static bool IsExternallyVisible(TypeDef? type) =>
        ObfuscatorHelpers.IsExternallyVisible(type);

    private static bool IsExternallyVisible(MethodDef? method) =>
        ObfuscatorHelpers.IsExternallyVisible(method);

    private static bool IsExternallyVisible(FieldDef field) =>
        ObfuscatorHelpers.IsExternallyVisible(field);

    private static bool MatchesPattern(string value, string pattern) => WildcardMatcher.IsMatch(value, pattern);
}
