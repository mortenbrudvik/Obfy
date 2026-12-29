using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Assembly;

/// <summary>
/// Removes debug information and unnecessary metadata from assemblies.
/// </summary>
public class MetadataRemovalObfuscator : IObfuscator
{
    private readonly ILogger<MetadataRemovalObfuscator> _logger;

    public MetadataRemovalObfuscator(ILogger<MetadataRemovalObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "MetadataRemoval";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.MetadataRemoval;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.Assembly;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) =>
        settings.Metadata.RemoveDebugInfo ||
        settings.Metadata.RemoveAttributes ||
        settings.Metadata.StripDocumentation ||
        settings.Metadata.StripAssemblyMetadata ||
        settings.Metadata.StripParameterNames ||
        settings.Metadata.PruneUnusedMetadata ||
        settings.Metadata.StripNullabilityAttributes;

    /// <inheritdoc/>
    public Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var module = context.RequireModule();
        var settings = context.Settings.Metadata;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting metadata removal");

        try
        {
            if (settings.RemoveDebugInfo)
            {
                stats.MetadataItemsRemoved += RemoveDebugInfo(module, keepPdbForPrivateEmission: settings.EmitPrivatePdb);
            }

            if (settings.RemoveAttributes || settings.StripNullabilityAttributes)
            {
                var attributesToRemove = BuildAttributeRemovalSet(settings);
                stats.MetadataItemsRemoved += RemoveAttributes(
                    module, context, attributesToRemove, settings.StripNullabilityAttributes);
            }

            if (settings.StripDocumentation)
            {
                stats.MetadataItemsRemoved += StripDocumentation(module);
            }

            if (settings.StripAssemblyMetadata && module.Assembly is not null)
            {
                stats.MetadataItemsRemoved += RemoveAttributesFrom(
                    module.Assembly.CustomAttributes,
                    AssemblyMetadataAttributes,
                    context.Settings.Exclusions);
            }

            if (settings.StripParameterNames)
            {
                stats.MetadataItemsRemoved += StripParameterNames(module, context, cancellationToken);
            }

            if (settings.PruneUnusedMetadata ||
                settings.RemoveAttributes ||
                (context.Settings.StringEncryption.Enabled && context.Settings.StringEncryption.EncryptConstantStrings))
            {
                stats.MetadataItemsRemoved += StripUnusedLiteralFields(module, context);
            }

            if (settings.PruneUnusedMetadata)
            {
                stats.MetadataItemsRemoved += PruneUnusedMetadata(module, context, cancellationToken);
            }

            if (settings.RemoveAttributes)
            {
                stats.MetadataItemsRemoved += StripObfuscationAttributes(module, context);
            }

            _logger.LogInformation("Removed {Count} metadata items", stats.MetadataItemsRemoved);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Metadata removal failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Metadata removal failed: {ex.Message}", ex));
        }
    }

    private int RemoveDebugInfo(ModuleDef module, bool keepPdbForPrivateEmission)
    {
        var count = 0;

        // Compiler-built assemblies store DebuggableAttribute on the assembly, not the module.
        count += RemoveDebuggableAttributes(module.CustomAttributes);
        if (module.Assembly != null)
            count += RemoveDebuggableAttributes(module.Assembly.CustomAttributes);

        if (keepPdbForPrivateEmission)
        {
            _logger.LogDebug("Removed debug attributes ({Count}); preserving in-memory PDB state for private Portable PDB emission", count);
            return count;
        }

        // Remove debug symbols from methods
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (method.Body?.PdbMethod != null)
                {
                    method.Body.PdbMethod = null;
                    count++;
                }

                // Clear local variable names
                if (method.Body?.Variables != null)
                {
                    foreach (var local in method.Body.Variables)
                    {
                        if (!string.IsNullOrEmpty(local.Name))
                        {
                            local.Name = null;
                            count++;
                        }
                    }
                }
            }
        }

        _logger.LogDebug("Removed debug info: {Count} items", count);
        return count;
    }

    private static readonly HashSet<string> RemovableAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute",
        "System.Diagnostics.DebuggerNonUserCodeAttribute",
        "System.Diagnostics.DebuggerStepThroughAttribute",
        "System.Diagnostics.DebuggerHiddenAttribute",
        "System.Diagnostics.DebuggerDisplayAttribute",
        "System.Diagnostics.DebuggerBrowsableAttribute",
        "System.Diagnostics.DebuggerTypeProxyAttribute",
        "System.Diagnostics.DebuggerVisualizerAttribute",
        "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute",
        "System.CodeDom.Compiler.GeneratedCodeAttribute",
        "System.ComponentModel.DescriptionAttribute"
    };

    private static readonly HashSet<string> NullabilityAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute"
    };

    private static readonly HashSet<string> NonRootingAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute",
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.NullablePublicOnlyAttribute",
        "System.Runtime.CompilerServices.NativeIntegerAttribute",
        "System.Runtime.CompilerServices.DynamicAttribute",
        "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.ScopedRefAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute",
        "System.Runtime.CompilerServices.ParamCollectionAttribute",
        "System.Diagnostics.DebuggerNonUserCodeAttribute",
        "System.Diagnostics.DebuggerStepThroughAttribute",
        "System.Diagnostics.DebuggerHiddenAttribute",
        "System.Diagnostics.DebuggerDisplayAttribute",
        "System.Diagnostics.DebuggerBrowsableAttribute",
        "System.Diagnostics.DebuggerTypeProxyAttribute",
        "System.Diagnostics.DebuggerVisualizerAttribute",
        "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute",
        "System.CodeDom.Compiler.GeneratedCodeAttribute"
    };

    private static readonly HashSet<string> AssemblyMetadataAttributes = new(StringComparer.Ordinal)
    {
        "System.Reflection.AssemblyCompanyAttribute",
        "System.Reflection.AssemblyProductAttribute",
        "System.Reflection.AssemblyConfigurationAttribute",
        "System.Reflection.AssemblyInformationalVersionAttribute",
        "System.Reflection.AssemblyDescriptionAttribute",
        "System.Reflection.AssemblyCopyrightAttribute",
        "System.Reflection.AssemblyTrademarkAttribute",
        "System.Reflection.AssemblyMetadataAttribute"
    };

    private static HashSet<string> BuildAttributeRemovalSet(MetadataSettings settings)
    {
        if (settings.RemoveAttributes && !settings.StripNullabilityAttributes)
            return RemovableAttributes;
        if (!settings.RemoveAttributes && settings.StripNullabilityAttributes)
            return NullabilityAttributes;

        var combined = new HashSet<string>(RemovableAttributes, StringComparer.Ordinal);
        combined.UnionWith(NullabilityAttributes);
        return combined;
    }

    private int RemoveAttributes(
        ModuleDef module,
        PipelineContext context,
        HashSet<string> toRemove,
        bool stripNullability)
    {
        var count = 0;
        var exclusions = context.Settings.Exclusions;
        // NOTE: CompilationRelaxationsAttribute (e.g. NoStringInterning) and
        // RuntimeCompatibilityAttribute (WrapNonExceptionThrows) are intentionally NOT removed.
        // Stripping them alters runtime throw-wrapping / string-interning behavior for little
        // obfuscation gain.

        // Remove from module and assembly
        count += RemoveAttributesFrom(module.CustomAttributes, toRemove, exclusions);
        count += RemoveAttributesFrom(module.Assembly?.CustomAttributes, toRemove, exclusions);

        // Remove from types and members
        foreach (var type in module.GetTypes())
        {
            if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                continue;

            var typeInScope = ObfuscationAttributeRules.MatchesInclusions(type, null, context.Settings.Inclusions);

            if (typeInScope && !ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.All, context.Warnings))
            {
                count += RemoveAttributesFrom(type.CustomAttributes, toRemove, exclusions);

                if (stripNullability)
                {
                    foreach (var iface in type.Interfaces)
                    {
                        count += RemoveAttributesFrom(iface.CustomAttributes, NullabilityAttributes, exclusions);
                    }
                }

                foreach (var genericParam in type.GenericParameters)
                {
                    count += RemoveAttributesFrom(genericParam.CustomAttributes, toRemove, exclusions);
                    if (stripNullability)
                    {
                        foreach (var constraint in genericParam.GenericParamConstraints)
                        {
                            count += RemoveAttributesFrom(constraint.CustomAttributes, NullabilityAttributes, exclusions);
                        }
                    }
                }
            }

            foreach (var method in type.Methods)
            {
                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                    continue;

                count += RemoveAttributesFrom(method.CustomAttributes, toRemove, exclusions);

                foreach (var genericParam in method.GenericParameters)
                {
                    count += RemoveAttributesFrom(genericParam.CustomAttributes, toRemove, exclusions);
                    if (stripNullability)
                    {
                        foreach (var constraint in genericParam.GenericParamConstraints)
                        {
                            count += RemoveAttributesFrom(constraint.CustomAttributes, NullabilityAttributes, exclusions);
                        }
                    }
                }

                // Walk ParamDefs (includes Sequence == 0 return parameter as well as argument parameters).
                foreach (var paramDef in method.ParamDefs)
                {
                    count += RemoveAttributesFrom(paramDef.CustomAttributes, toRemove, exclusions);
                }
            }

            if (!typeInScope)
                continue;

            foreach (var field in type.Fields)
            {
                if (ObfuscationAttributeRules.IsExcluded(field, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscatorHelpers.HasExcludedAttribute(field, exclusions))
                    continue;

                count += RemoveAttributesFrom(field.CustomAttributes, toRemove, exclusions);
            }

            foreach (var property in type.Properties)
            {
                if (ObfuscationAttributeRules.IsExcluded(property, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscatorHelpers.HasExcludedAttribute(property, exclusions))
                    continue;

                count += RemoveAttributesFrom(property.CustomAttributes, toRemove, exclusions);
            }

            foreach (var evt in type.Events)
            {
                if (ObfuscationAttributeRules.IsExcluded(evt, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscatorHelpers.HasExcludedAttribute(evt, exclusions))
                    continue;

                count += RemoveAttributesFrom(evt.CustomAttributes, toRemove, exclusions);
            }
        }

        _logger.LogDebug("Removed attributes: {Count} items", count);
        return count;
    }

    private static int RemoveDebuggableAttributes(CustomAttributeCollection attributes)
    {
        var count = 0;
        for (var i = attributes.Count - 1; i >= 0; i--)
        {
            if (attributes[i].TypeFullName == "System.Diagnostics.DebuggableAttribute")
            {
                attributes.RemoveAt(i);
                count++;
            }
        }

        return count;
    }

    private int RemoveAttributesFrom(
        CustomAttributeCollection? attributes,
        HashSet<string> toRemove,
        ExclusionRules exclusions)
    {
        if (attributes == null)
            return 0;

        var count = 0;
        for (var i = attributes.Count - 1; i >= 0; i--)
        {
            var name = attributes[i].TypeFullName;
            if (!toRemove.Contains(name))
                continue;
            if (exclusions.Attributes.Any(pattern => ObfuscatorHelpers.MatchesAttribute(name, pattern)))
                continue;

            attributes.RemoveAt(i);
            count++;
        }

        return count;
    }

    private int StripObfuscationAttributes(ModuleDef module, PipelineContext context)
    {
        const string obfuscationAttrName = "System.Reflection.ObfuscationAttribute";
        var exclusions = context.Settings.Exclusions;
        if (exclusions.Attributes.Any(pattern => ObfuscatorHelpers.MatchesAttribute(obfuscationAttrName, pattern)))
            return 0;

        var count = 0;
        count += RemoveObfuscationAttributesFrom(module.CustomAttributes);
        count += RemoveObfuscationAttributesFrom(module.Assembly?.CustomAttributes);

        foreach (var type in module.GetTypes())
        {
            count += RemoveObfuscationAttributesFrom(type.CustomAttributes);
            foreach (var method in type.Methods)
            {
                count += RemoveObfuscationAttributesFrom(method.CustomAttributes);
                foreach (var param in method.ParamDefs)
                {
                    if (param.HasCustomAttributes)
                        count += RemoveObfuscationAttributesFrom(param.CustomAttributes);
                }
            }
            foreach (var field in type.Fields)
                count += RemoveObfuscationAttributesFrom(field.CustomAttributes);
            foreach (var property in type.Properties)
                count += RemoveObfuscationAttributesFrom(property.CustomAttributes);
            foreach (var evt in type.Events)
                count += RemoveObfuscationAttributesFrom(evt.CustomAttributes);
        }

        _logger.LogDebug("Stripped ObfuscationAttribute instances: {Count}", count);
        return count;
    }

    private static int RemoveObfuscationAttributesFrom(CustomAttributeCollection? attributes)
    {
        if (attributes is null)
            return 0;

        var count = 0;
        for (var i = attributes.Count - 1; i >= 0; i--)
        {
            var attr = attributes[i];
            if (!string.Equals(attr.TypeFullName, "System.Reflection.ObfuscationAttribute", StringComparison.Ordinal))
                continue;

            var stripAfter = true;
            foreach (var named in attr.NamedArguments)
            {
                if (named.IsProperty &&
                    string.Equals(named.Name.String, "StripAfterObfuscation", StringComparison.Ordinal) &&
                    named.Value is bool flag &&
                    !flag)
                {
                    stripAfter = false;
                    break;
                }
            }

            if (!stripAfter)
                continue;

            attributes.RemoveAt(i);
            count++;
        }

        return count;
    }

    private int StripUnusedLiteralFields(ModuleDef module, PipelineContext context)
    {
        var referencedFields = new HashSet<FieldDef>();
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
                        referencedFields.Add(field);
                    }
                    else if (instr.Operand is MemberRef mr && mr.IsFieldRef)
                    {
                        var resolved = mr.ResolveField();
                        if (resolved is not null && resolved.Module == module)
                        {
                            referencedFields.Add(resolved);
                        }
                        else
                        {
                            var decl = mr.DeclaringType is TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } }
                                ? generic.TypeDefOrRef
                                : mr.DeclaringType;
                            if (decl is TypeDef localType && localType.Module == module &&
                                localType.FindField(mr.Name) is { } localField)
                            {
                                referencedFields.Add(localField);
                            }
                        }
                    }
                }
            }
        }

        var preservePublic = context.Settings.SymbolRenaming.PreservePublicApi;
        var hasInternalsVisibleTo = HasInternalsVisibleTo(module);
        var exclusions = context.Settings.Exclusions;
        var count = 0;
        var removedUserField = false;

        foreach (var type in module.GetTypes())
        {
            if (type.IsEnum)
                continue;

            var isInjectedHelper = RuntimeInjection.IsInjectedHelper(context, type);
            if (!isInjectedHelper)
            {
                if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscatorHelpers.IsExcluded(type, exclusions))
                {
                    continue;
                }
            }

            for (var i = type.Fields.Count - 1; i >= 0; i--)
            {
                var field = type.Fields[i];
                if (!field.IsLiteral || field.HasCustomAttributes || referencedFields.Contains(field))
                    continue;

                if (!isInjectedHelper)
                {
                    if (preservePublic && ObfuscatorHelpers.IsExternallyVisible(field))
                        continue;
                    if (preservePublic && hasInternalsVisibleTo && !field.IsPrivate && IsInternallyVisibleType(type))
                        continue;
                    if (ObfuscationAttributeRules.IsExcluded(field, ObfuscationFeature.All, context.Warnings) ||
                        ObfuscatorHelpers.HasExcludedAttribute(field, exclusions))
                    {
                        continue;
                    }
                }

                field.Constant = null;
                type.Fields.RemoveAt(i);
                count++;
                if (!isInjectedHelper)
                    removedUserField = true;
            }
        }

        if (removedUserField)
            context.FieldMetadataPruned = true;

        _logger.LogDebug("Stripped unused literal fields: {Count}", count);
        return count;
    }

    private int StripDocumentation(ModuleDef module)
    {
        var count = 0;

        // Remove embedded XML documentation only. A resource whose name ends in .xml
        // (config.xml, data.xml) is kept unless its content is a compiler doc file.
        for (var i = module.Resources.Count - 1; i >= 0; i--)
        {
            var resource = module.Resources[i];
            if (IsXmlDocumentation(resource))
            {
                module.Resources.RemoveAt(i);
                count++;
            }
        }

        _logger.LogDebug("Stripped documentation: {Count} items", count);
        return count;
    }

    private static bool IsXmlDocumentation(Resource resource)
    {
        if (resource is not EmbeddedResource embedded)
            return false;
        if (!embedded.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return false;

        string text;
        try
        {
            var data = embedded.CreateReader().ToArray();
            var length = Math.Min(data.Length, 16 * 1024);
            text = Encoding.UTF8.GetString(data, 0, length);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            return false;
        }

        return HasDocElement(text, "doc") && HasDocElement(text, "members");
    }

    private static bool HasDocElement(string text, string name)
    {
        var needle = "<" + name;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var after = index + needle.Length;
            if (after >= text.Length)
                return false;

            var next = text[after];
            if (next is '>' or ' ' or '\t' or '\r' or '\n' or '/')
                return true;

            index = after;
        }

        return false;
    }

    private int StripParameterNames(ModuleDef module, PipelineContext context, CancellationToken cancellationToken)
    {
        var count = 0;
        var preservePublic = context.Settings.SymbolRenaming.PreservePublicApi;
        var hasInternalsVisibleTo = HasInternalsVisibleTo(module);
        var xamlTypes = XamlAssemblyInspector.CollectReferencedTypes(module);
        var interfaceMethods = CollectInterfaceImplementingMethods(module);

        foreach (var type in module.GetTypes())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (RuntimeInjection.IsInjectedHelper(context, type))
                continue;
            if (type.IsGlobalModuleType || type.IsInterface || type.IsImport ||
                ObfuscatorHelpers.IsComVisibleTrue(type) || ObfuscatorHelpers.IsDelegateType(type))
                continue;
            if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                continue;
            if (ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Renaming) &&
                ObfuscationAttributeRules.ApplyToMembers(type, ObfuscationFeature.Renaming))
                continue;
            if (IsXamlBindableType(type, context, xamlTypes))
                continue;

            foreach (var method in type.Methods)
            {
                if (method.IsConstructor || method.IsStaticConstructor ||
                    method.IsVirtual || method.IsAbstract || method.HasOverrides ||
                    method.IsPinvokeImpl || method.IsRuntimeSpecialName || method.IsSpecialName)
                    continue;
                if (preservePublic && ObfuscatorHelpers.IsExternallyVisible(method))
                    continue;
                if (preservePublic && hasInternalsVisibleTo && IsInternallyVisibleMethod(method))
                    continue;
                if (interfaceMethods.Contains(method))
                    continue;
                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                    continue;
                if (ObfuscationAttributeRules.IsExcluded(method, ObfuscationFeature.Renaming))
                    continue;
                if (ObfuscatorHelpers.IsComVisibleTrue(method))
                    continue;

                foreach (var paramDef in method.ParamDefs)
                {
                    if (paramDef.Sequence > 0 && !UTF8String.IsNullOrEmpty(paramDef.Name))
                    {
                        paramDef.Name = UTF8String.Empty;
                        count++;
                    }
                }
            }
        }

        _logger.LogDebug("Stripped parameter names: {Count} items", count);
        return count;
    }

    private int PruneUnusedMetadata(ModuleDef module, PipelineContext context, CancellationToken cancellationToken)
    {
        var state = new PruneReachabilityState(module, context);
        state.TraceAll(cancellationToken);

        var pruned = 0;

        foreach (var type in module.GetTypes().ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.IsTypeReachable(type))
                continue;

            for (var i = type.Methods.Count - 1; i >= 0; i--)
            {
                var method = type.Methods[i];
                if (!state.IsMethodReachable(method) && state.CanPruneMethod(method))
                {
                    type.Methods.RemoveAt(i);
                    pruned++;
                }
            }
        }

        for (var i = module.Types.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = module.Types[i];
            pruned += PruneNestedTypes(type, state, cancellationToken);

            if (!state.IsTypeReachable(type) &&
                type.NestedTypes.Count == 0 &&
                !type.Methods.Any(state.IsMethodReachable) &&
                state.CanPruneType(type))
            {
                module.Types.RemoveAt(i);
                pruned++;
            }
        }

        if (pruned > 0)
        {
            context.MetadataPruned = true;
            PruneMethodEncryptionMetadata(module, context);
        }

        _logger.LogDebug("Pruned unused metadata: {Count} items", pruned);
        return pruned;
    }

    private static void PruneMethodEncryptionMetadata(ModuleDef module, PipelineContext context)
    {
        var meta = context.MethodEncryptionMetadata;
        if (meta is null || meta.Groups.Count > 0 || meta.Entries.Count == 0)
            return;

        var liveMethods = new HashSet<MethodDef>();
        foreach (var type in module.GetTypes())
        {
            foreach (var m in type.Methods)
                liveMethods.Add(m);
        }

        var surviving = new List<EncryptedMethodBody>(meta.Entries.Count);
        foreach (var entry in meta.Entries)
        {
            if (liveMethods.Contains(entry.Method))
                surviving.Add(entry);
        }

        if (surviving.Count == meta.Entries.Count)
            return;

        if (surviving.Count == 0)
        {
            meta.ClearMasterKey();
            context.MethodEncryptionMetadata = null;
            return;
        }

        var rebuilt = new MethodEncryptionMetadata(surviving, meta.MasterKey, meta.Groups, meta.BuildParams)
        {
            IsJitHook = meta.IsJitHook
        };
        context.MethodEncryptionMetadata = rebuilt;
    }

    private static int PruneNestedTypes(
        TypeDef parent,
        PruneReachabilityState state,
        CancellationToken cancellationToken)
    {
        var pruned = 0;
        for (var i = parent.NestedTypes.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nested = parent.NestedTypes[i];
            pruned += PruneNestedTypes(nested, state, cancellationToken);

            if (!state.IsTypeReachable(nested) &&
                nested.NestedTypes.Count == 0 &&
                !nested.Methods.Any(state.IsMethodReachable) &&
                state.CanPruneType(nested))
            {
                parent.NestedTypes.RemoveAt(i);
                pruned++;
            }
        }

        return pruned;
    }

    private sealed class PruneReachabilityState
    {
        private readonly ModuleDef _module;
        private readonly PipelineContext _context;
        private readonly bool _hasInternalsVisibleTo;
        private readonly HashSet<string> _xamlTypes;
        private readonly HashSet<MethodDef> _interfaceMethods;
        private readonly HashSet<MethodDef> _accessorMethods;
        private readonly HashSet<MethodDef> _encryptedMethods;
        private readonly HashSet<TypeDef> _reachableTypes = new();
        private readonly HashSet<MethodDef> _reachableMethods = new();
        private readonly Queue<TypeDef> _typeQueue = new();
        private readonly Queue<MethodDef> _methodQueue = new();

        public PruneReachabilityState(ModuleDef module, PipelineContext context)
        {
            _module = module;
            _context = context;
            _hasInternalsVisibleTo = HasInternalsVisibleTo(module);
            _xamlTypes = XamlAssemblyInspector.CollectReferencedTypes(module);
            _interfaceMethods = CollectInterfaceImplementingMethods(module);
            _accessorMethods = CollectAccessorMethods(module);
            _encryptedMethods = CollectEncryptedMethods(context);
        }

        public bool IsTypeReachable(TypeDef type) => _reachableTypes.Contains(type);

        public bool IsMethodReachable(MethodDef method) => _reachableMethods.Contains(method);

        public bool CanPruneType(TypeDef type)
        {
            if (type.IsGlobalModuleType)
                return false;
            if (RuntimeInjection.IsInjectedHelper(_context, type) || ObfuscatorHelpers.IsPinnedAttributeType(type))
                return false;
            if (IsTypeProtectedByRules(type))
                return false;
            if (ObfuscatorHelpers.IsExternallyVisible(type))
                return false;
            if (_hasInternalsVisibleTo && IsInternallyVisibleType(type))
                return false;
            if (_context.Settings.Inclusions.HasAny &&
                !ObfuscationAttributeRules.TypeMayContainInclusions(type, _context.Settings.Inclusions))
                return false;
            if (type.IsInterface || type.IsEnum || type.IsImport || type.IsSerializable || IsSpecialBaseKind(type))
                return false;
            if (_module.EntryPoint?.DeclaringType == type)
                return false;
            if (type.Name.String.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal))
                return false;
            if (type.Fields.Any(static f => f.HasFieldRVA))
                return false;
            if (HasMeaningfulCustomAttribute(type) ||
                type.Fields.Any(HasMeaningfulCustomAttribute) ||
                type.Properties.Any(HasMeaningfulCustomAttribute) ||
                type.Events.Any(HasMeaningfulCustomAttribute))
            {
                return false;
            }

            return true;
        }

        public bool CanPruneMethod(MethodDef method)
        {
            if (method == _module.EntryPoint || method.DeclaringType is null || method.DeclaringType.IsGlobalModuleType)
                return false;
            if (RuntimeInjection.IsInjectedHelper(_context, method.DeclaringType))
                return false;
            if (IsMethodProtectedByRules(method))
                return false;
            if (ObfuscatorHelpers.IsExternallyVisible(method))
                return false;
            if (_hasInternalsVisibleTo && IsInternallyVisibleMethod(method))
                return false;
            if (_context.Settings.Inclusions.HasAny &&
                !ObfuscationAttributeRules.MatchesInclusions(method.DeclaringType, method, _context.Settings.Inclusions))
                return false;
            if (method.IsConstructor || method.IsStaticConstructor ||
                method.IsVirtual || method.IsAbstract || method.HasOverrides ||
                method.IsPinvokeImpl || method.IsRuntimeSpecialName || method.IsSpecialName ||
                method.IsInternalCall || method.IsNative || method.IsUnmanaged ||
                method.IsUnmanagedExport || method.ExportInfo is not null || method.IsRuntime ||
                method.DeclaringType.IsInterface)
                return false;
            if (_accessorMethods.Contains(method) ||
                _interfaceMethods.Contains(method) ||
                _encryptedMethods.Contains(method))
                return false;
            if (HasMeaningfulCustomAttribute(method) ||
                method.ParamDefs.Any(HasMeaningfulCustomAttribute) ||
                method.GenericParameters.Any(HasMeaningfulCustomAttribute))
                return false;

            return true;
        }

        public void TraceAll(CancellationToken cancellationToken)
        {
            SeedRoots();

            while (_typeQueue.Count > 0 || _methodQueue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                while (_typeQueue.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TraceType(_typeQueue.Dequeue());
                }

                while (_methodQueue.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TraceMethod(_methodQueue.Dequeue());
                }
            }
        }

        private void SeedRoots()
        {
            TraceCustomAttributes(_module);
            if (_module.Assembly is { } assembly)
            {
                TraceCustomAttributes(assembly);
                foreach (var sec in assembly.DeclSecurities)
                    TraceSecurityAttributes(sec);
            }

            foreach (var exported in _module.ExportedTypes)
            {
                if (exported.Implementation is not FileDef)
                    continue;
                var resolved = FindTypeInModule(_module, exported.TypeNamespace, exported.TypeName);
                if (resolved is not null)
                    MarkTypeReachable(resolved);
            }

            if (_module.GlobalType is { } globalType)
                MarkTypeReachable(globalType);

            if (_module.EntryPoint is { } entryPoint)
                MarkMethodReachable(entryPoint);

            foreach (var encrypted in _encryptedMethods)
                MarkMethodReachable(encrypted);

            foreach (var type in _module.GetTypes())
            {
                var xamlBindable = IsXamlBindableType(type, _context, _xamlTypes);
                if (xamlBindable || !CanPruneType(type))
                    MarkTypeReachable(type);

                foreach (var method in type.Methods)
                {
                    if (xamlBindable ||
                        HasMeaningfulCustomAttribute(method) ||
                        method.ParamDefs.Any(HasMeaningfulCustomAttribute) ||
                        method.GenericParameters.Any(HasMeaningfulCustomAttribute) ||
                        method.IsUnmanagedExport ||
                        method.ExportInfo is not null ||
                        IsMethodProtectedByRules(method) ||
                        (_context.Settings.Inclusions.HasAny &&
                         !ObfuscationAttributeRules.MatchesInclusions(method.DeclaringType, method, _context.Settings.Inclusions)))
                    {
                        MarkMethodReachable(method);
                    }
                }
            }
        }

        private void MarkTypeReachable(TypeDef? type)
        {
            if (type is null || type.Module != _module)
                return;

            if (_reachableTypes.Add(type))
                _typeQueue.Enqueue(type);
        }

        private void MarkMethodReachable(MethodDef? method)
        {
            if (method is null || method.Module != _module)
                return;

            if (method.DeclaringType is not null)
                MarkTypeReachable(method.DeclaringType);

            if (_reachableMethods.Add(method))
                _methodQueue.Enqueue(method);
        }

        private void TraceType(TypeDef type)
        {
            if (type.DeclaringType is not null)
                MarkTypeReachable(type.DeclaringType);

            TraceTypeRefOrSpec(type.BaseType);

            foreach (var iface in type.Interfaces)
            {
                TraceTypeRefOrSpec(iface.Interface);
                TraceCustomAttributes(iface);
            }

            TraceGenericParameters(type.GenericParameters);
            TraceCustomAttributes(type);
            foreach (var sec in type.DeclSecurities)
                TraceSecurityAttributes(sec);

            foreach (var field in type.Fields)
            {
                TraceTypeSig(field.FieldType);
                TraceCustomAttributes(field);
                if (field.MarshalType is CustomMarshalType customMarshal)
                    TraceTypeRefOrSpec(customMarshal.CustomMarshaler);
            }

            foreach (var prop in type.Properties)
            {
                TraceCallingConventionSig(prop.PropertySig);
                TraceCustomAttributes(prop);
                MarkMethodReachable(prop.GetMethod);
                MarkMethodReachable(prop.SetMethod);
                foreach (var other in prop.OtherMethods)
                    MarkMethodReachable(other);
            }

            foreach (var evt in type.Events)
            {
                TraceTypeRefOrSpec(evt.EventType);
                TraceCustomAttributes(evt);
                MarkMethodReachable(evt.AddMethod);
                MarkMethodReachable(evt.RemoveMethod);
                MarkMethodReachable(evt.InvokeMethod);
                foreach (var other in evt.OtherMethods)
                    MarkMethodReachable(other);
            }

            foreach (var method in type.Methods)
            {
                if (!CanPruneMethod(method))
                    MarkMethodReachable(method);
            }
        }

        private void TraceMethod(MethodDef method)
        {
            if (method.DeclaringType is not null)
                MarkTypeReachable(method.DeclaringType);

            TraceCallingConventionSig(method.MethodSig);
            TraceGenericParameters(method.GenericParameters);
            foreach (var pd in method.ParamDefs)
            {
                TraceCustomAttributes(pd);
                if (pd.MarshalType is CustomMarshalType customMarshal)
                    TraceTypeRefOrSpec(customMarshal.CustomMarshaler);
            }
            TraceCustomAttributes(method);
            foreach (var sec in method.DeclSecurities)
                TraceSecurityAttributes(sec);

            foreach (var ov in method.Overrides)
            {
                TraceMethodOperand(ov.MethodBody);
                TraceMethodOperand(ov.MethodDeclaration);
            }

            if (method.Body is null)
                return;

            foreach (var local in method.Body.Variables)
                TraceTypeSig(local.Type);

            foreach (var eh in method.Body.ExceptionHandlers)
                TraceTypeRefOrSpec(eh.CatchType);

            foreach (var instr in method.Body.Instructions)
            {
                switch (instr.Operand)
                {
                    case MethodDef md:
                        MarkMethodReachable(md);
                        break;
                    case MethodSpec ms:
                        TraceMethodOperand(ms.Method);
                        TraceCallingConventionSig(ms.GenericInstMethodSig);
                        TraceCustomAttributes(ms);
                        break;
                    case MemberRef mr:
                        TraceMemberRef(mr);
                        break;
                    case FieldDef fd:
                        MarkTypeReachable(fd.DeclaringType);
                        TraceTypeSig(fd.FieldType);
                        break;
                    case ITypeDefOrRef tdor:
                        TraceTypeRefOrSpec(tdor);
                        break;
                    case StandAloneSig sas:
                        TraceCallingConventionSig(sas.MethodSig);
                        TraceCallingConventionSig(sas.LocalSig);
                        TraceCustomAttributes(sas);
                        break;
                }
            }
        }

        private void TraceMethodOperand(IMethod? method)
        {
            switch (method)
            {
                case MethodDef md:
                    MarkMethodReachable(md);
                    break;
                case MemberRef mr:
                    TraceMemberRef(mr);
                    break;
                case MethodSpec ms:
                    TraceMethodOperand(ms.Method);
                    TraceCallingConventionSig(ms.GenericInstMethodSig);
                    TraceCustomAttributes(ms);
                    break;
            }
        }

        private void TraceMemberRef(MemberRef mr)
        {
            TraceTypeRefOrSpec(mr.Class as ITypeDefOrRef);
            if (mr.Class is MethodDef vararg)
                MarkMethodReachable(vararg);

            TraceCallingConventionSig(mr.Signature);
            TraceCustomAttributes(mr);

            var targetType = ResolveTypeRefOrSpecInModule(mr.Class as ITypeDefOrRef, _module);
            if (targetType is null)
                return;

            MarkTypeReachable(targetType);
            if (mr.IsFieldRef)
                return;

            var comparer = new SigComparer();
            var targetSig = mr.MethodSig is null ? null : NormalizeMethodSigForComparison(mr.MethodSig);
            foreach (var (ancType, ancArgs) in TypeAndBasesInModule(targetType, _module))
            {
                foreach (var candidate in ancType.Methods)
                {
                    if (candidate.Name != mr.Name)
                        continue;

                    if (targetSig is null || candidate.MethodSig is null)
                    {
                        MarkMethodReachable(candidate);
                        continue;
                    }

                    var candidateSig = ancArgs is null
                        ? NormalizeMethodSigForComparison(candidate.MethodSig)
                        : ObfuscatorHelpers.SubstituteMethodArgs(candidate.MethodSig, ancArgs);
                    if (comparer.Equals(candidateSig, targetSig))
                        MarkMethodReachable(candidate);
                }
            }
        }

        private void TraceGenericParameters(IList<GenericParam> genericParams)
        {
            foreach (var gp in genericParams)
            {
                TraceCustomAttributes(gp);
                foreach (var constraint in gp.GenericParamConstraints)
                {
                    TraceTypeRefOrSpec(constraint.Constraint);
                    TraceCustomAttributes(constraint);
                }
            }
        }

        private void TraceCustomAttributes(IHasCustomAttribute provider)
        {
            if (!provider.HasCustomAttributes)
                return;

            foreach (var attr in provider.CustomAttributes)
            {
                TraceTypeRefOrSpec(attr.AttributeType);
                if (attr.Constructor is MethodDef ctorDef)
                    MarkMethodReachable(ctorDef);
                else if (attr.Constructor is MemberRef ctorRef)
                    TraceMemberRef(ctorRef);

                if (attr.IsRawBlob)
                    continue;

                foreach (var arg in attr.ConstructorArguments)
                    TraceCaArgument(arg);
                foreach (var named in attr.NamedArguments)
                {
                    TraceTypeSig(named.Type);
                    TraceCaArgument(named.Argument);
                }
            }
        }

        private void TraceSecurityAttributes(DeclSecurity sec)
        {
            TraceCustomAttributes(sec);
            foreach (var sa in sec.SecurityAttributes)
            {
                TraceTypeRefOrSpec(sa.AttributeType);
                foreach (var named in sa.NamedArguments)
                {
                    TraceTypeSig(named.Type);
                    TraceCaArgument(named.Argument);
                }
            }
        }

        private void TraceCaArgument(CAArgument arg)
        {
            TraceTypeSig(arg.Type);
            switch (arg.Value)
            {
                case TypeSig sig:
                    TraceTypeSig(sig);
                    break;
                case CAArgument boxed:
                    TraceCaArgument(boxed);
                    break;
                case IList<CAArgument> list:
                    foreach (var elem in list)
                        TraceCaArgument(elem);
                    break;
            }
        }

        private void TraceTypeRefOrSpec(ITypeDefOrRef? tdor)
        {
            switch (tdor)
            {
                case TypeDef td:
                    MarkTypeReachable(td);
                    break;
                case TypeRef tr:
                    TraceCustomAttributes(tr);
                    var resolved = ResolveTypeRefInModule(tr, _module);
                    if (resolved is not null)
                        MarkTypeReachable(resolved);
                    break;
                case TypeSpec ts:
                    TraceTypeSig(ts.TypeSig);
                    TraceCustomAttributes(ts);
                    break;
            }
        }

        private void TraceTypeSig(TypeSig? sig)
        {
            for (; sig is not null; sig = sig.Next)
            {
                switch (sig)
                {
                    case GenericInstSig gis:
                        TraceTypeSig(gis.GenericType);
                        foreach (var arg in gis.GenericArguments)
                            TraceTypeSig(arg);
                        break;
                    case TypeDefOrRefSig tdorSig:
                        TraceTypeRefOrSpec(tdorSig.TypeDefOrRef);
                        break;
                    case ModifierSig mod:
                        TraceTypeRefOrSpec(mod.Modifier);
                        break;
                    case FnPtrSig fn:
                        TraceCallingConventionSig(fn.MethodSig);
                        break;
                }
            }
        }

        private void TraceCallingConventionSig(CallingConventionSig? sig)
        {
            switch (sig)
            {
                case MethodBaseSig mbs:
                    TraceTypeSig(mbs.RetType);
                    foreach (var p in mbs.Params)
                        TraceTypeSig(p);
                    if (mbs.ParamsAfterSentinel is not null)
                    {
                        foreach (var p in mbs.ParamsAfterSentinel)
                            TraceTypeSig(p);
                    }
                    break;
                case FieldSig fs:
                    TraceTypeSig(fs.Type);
                    break;
                case LocalSig ls:
                    foreach (var v in ls.Locals)
                        TraceTypeSig(v);
                    break;
                case GenericInstMethodSig gims:
                    foreach (var arg in gims.GenericArguments)
                        TraceTypeSig(arg);
                    break;
            }
        }

        private bool IsTypeProtectedByRules(TypeDef type)
        {
            for (var current = type; current is not null; current = current.DeclaringType)
            {
                if (ObfuscatorHelpers.IsExcluded(current, _context.Settings.Exclusions) ||
                    ObfuscatorHelpers.IsComVisibleTrue(current) ||
                    IsXamlBindableType(current, _context, _xamlTypes))
                {
                    return true;
                }
            }

            return ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.All) ||
                   ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Renaming) ||
                   ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Pruning) ||
                   MemberRuleEvaluator.MatchesAnyRule(type, _context.Settings.Exclusions.Rules, ObfuscationFeature.Pruning) ||
                   MemberRuleEvaluator.MatchesAnyRule(type, _context.Settings.Exclusions.Rules, ObfuscationFeature.Renaming);
        }

        private bool IsMethodProtectedByRules(MethodDef method) =>
            ObfuscatorHelpers.MethodMatchesExclusion(method, _context.Settings.Exclusions) ||
            ObfuscatorHelpers.HasExcludedAttribute(method, _context.Settings.Exclusions) ||
            ObfuscatorHelpers.IsComVisibleTrue(method) ||
            ObfuscationAttributeRules.IsExcluded(method, ObfuscationFeature.All) ||
            ObfuscationAttributeRules.IsExcluded(method, ObfuscationFeature.Renaming) ||
            ObfuscationAttributeRules.IsExcluded(method, ObfuscationFeature.Pruning) ||
            MemberRuleEvaluator.MatchesAnyRule(method, _context.Settings.Exclusions.Rules, ObfuscationFeature.Pruning) ||
            MemberRuleEvaluator.MatchesAnyRule(method, _context.Settings.Exclusions.Rules, ObfuscationFeature.Renaming);

        private static bool HasMeaningfulCustomAttribute(IHasCustomAttribute provider)
        {
            if (!provider.HasCustomAttributes)
                return false;

            foreach (var attr in provider.CustomAttributes)
            {
                if (!NonRootingAttributes.Contains(attr.TypeFullName))
                    return true;
            }

            return false;
        }

        private static bool IsSpecialBaseKind(TypeDef type)
        {
            var visited = new HashSet<TypeDef>();
            var currentRef = type.BaseType;
            while (currentRef is not null)
            {
                var unwrapped = currentRef switch
                {
                    TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } => generic.TypeDefOrRef,
                    TypeSpec { TypeSig: ClassOrValueTypeSig plain } => plain.TypeDefOrRef,
                    _ => currentRef
                };
                var fullName = unwrapped?.FullName;
                if (fullName is "System.Attribute" or "System.Exception" or "System.Delegate" or "System.MulticastDelegate")
                    return true;

                var resolved = unwrapped?.ResolveTypeDef();
                if (resolved is null || !visited.Add(resolved))
                    break;

                currentRef = resolved.BaseType;
            }

            return false;
        }

        private static HashSet<MethodDef> CollectAccessorMethods(ModuleDef module)
        {
            var accessors = new HashSet<MethodDef>();
            foreach (var type in module.GetTypes())
            {
                foreach (var prop in type.Properties)
                {
                    if (prop.GetMethod is not null)
                        accessors.Add(prop.GetMethod);
                    if (prop.SetMethod is not null)
                        accessors.Add(prop.SetMethod);
                    foreach (var other in prop.OtherMethods)
                        accessors.Add(other);
                }

                foreach (var evt in type.Events)
                {
                    if (evt.AddMethod is not null)
                        accessors.Add(evt.AddMethod);
                    if (evt.RemoveMethod is not null)
                        accessors.Add(evt.RemoveMethod);
                    if (evt.InvokeMethod is not null)
                        accessors.Add(evt.InvokeMethod);
                    foreach (var other in evt.OtherMethods)
                        accessors.Add(other);
                }
            }

            return accessors;
        }

        private static HashSet<MethodDef> CollectEncryptedMethods(PipelineContext context)
        {
            var set = new HashSet<MethodDef>();
            // Only pin encrypted methods when lazy groups are active (DecryptGroup call sites embed fixed slice indices).
            // In eager / JIT-hook modes, MetadataRemovalObfuscator prunes dead methods and filters MethodEncryptionMetadata.Entries.
            if (context.MethodEncryptionMetadata is { Groups.Count: > 0, Entries: { Count: > 0 } entries })
            {
                foreach (var entry in entries)
                    set.Add(entry.Method);
            }

            return set;
        }
    }

    private static bool IsXamlBindableType(
        TypeDef type,
        PipelineContext context,
        IReadOnlySet<string>? xamlReferencedTypes)
    {
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            if (ObfuscatorHelpers.LooksLikeXamlBindable(current) ||
                IsTypeNameInSet(current, context.XamlExcludedTypes) ||
                IsTypeNameInSet(current, xamlReferencedTypes))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTypeNameInSet(TypeDef type, IReadOnlySet<string>? set)
    {
        if (set is null || set.Count == 0)
            return false;

        var fullName = type.FullName;
        if (set.Contains(fullName))
            return true;

        if (fullName.IndexOf('/') >= 0)
        {
            return set.Contains(fullName.Replace('/', '.')) ||
                   set.Contains(fullName.Replace('/', '+'));
        }

        return false;
    }

    private static HashSet<MethodDef> CollectInterfaceImplementingMethods(ModuleDef module)
    {
        var result = new HashSet<MethodDef>();
        var comparer = new SigComparer();

        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                foreach (var ov in method.Overrides)
                {
                    result.Add(method);
                    var body = ResolveMethodInModule(ov.MethodBody, module);
                    if (body is not null)
                        result.Add(body);

                    var decl = ResolveMethodInModule(ov.MethodDeclaration, module);
                    if (decl is not null)
                        result.Add(decl);
                }
            }

            if (type.Interfaces.Count == 0)
                continue;

            var queue = new Queue<(ITypeDefOrRef Interface, IList<TypeSig>? ParentArgs)>();
            foreach (var iface in type.Interfaces)
            {
                if (iface.Interface is not null)
                    queue.Enqueue((iface.Interface, null));
            }

            var visited = new HashSet<(TypeDef Type, IList<TypeSig>? Arguments)>(
                ObfuscatorHelpers.InterfaceInstantiationComparer.Instance);
            while (queue.Count > 0)
            {
                var (ifaceRef, parentArgs) = queue.Dequeue();
                var ifaceDef = ResolveTypeRefOrSpecAny(ifaceRef, module, parentArgs, out var ifaceArgs);
                if (ifaceDef is null || !visited.Add((ifaceDef, ifaceArgs)))
                    continue;

                foreach (var ifaceMethod in ifaceDef.Methods)
                {
                    if (ifaceMethod.MethodSig is null)
                        continue;

                    var targetSig = ifaceArgs is null
                        ? ifaceMethod.MethodSig
                        : ObfuscatorHelpers.SubstituteMethodArgs(ifaceMethod.MethodSig, ifaceArgs);

                    foreach (var (ancType, ancArgs) in TypeAndBasesInModule(type, module))
                    {
                        var found = false;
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
                                : ObfuscatorHelpers.SubstituteMethodArgs(candidate.MethodSig, ancArgs);
                            if (comparer.Equals(candidateSig, targetSig))
                            {
                                result.Add(candidate);
                                found = true;
                            }
                        }

                        if (found)
                            break;
                    }
                }

                foreach (var baseIface in ifaceDef.Interfaces)
                {
                    if (baseIface.Interface is not null)
                        queue.Enqueue((baseIface.Interface, ifaceArgs));
                }
            }
        }

        return result;
    }

    private static TypeDef? ResolveTypeRefOrSpecAny(
        ITypeDefOrRef? tdor,
        ModuleDef module,
        IList<TypeSig>? parentArgs,
        out IList<TypeSig>? typeArgs)
    {
        typeArgs = null;
        switch (tdor)
        {
            case TypeDef td:
                return td;
            case TypeRef tr:
                return ResolveTypeRefInModule(tr, module) ?? tr.ResolveTypeDef();
            case TypeSpec { TypeSig: GenericInstSig gis }:
                typeArgs = parentArgs is null
                    ? gis.GenericArguments
                    : gis.GenericArguments.Select(a => ObfuscatorHelpers.SubstituteTypeArgs(a, parentArgs)!).ToList();
                return ResolveTypeRefOrSpecAny(gis.GenericType?.TypeDefOrRef, module, parentArgs: null, out _);
            case TypeSpec { TypeSig: ClassOrValueTypeSig cv }:
                return ResolveTypeRefOrSpecAny(cv.TypeDefOrRef, module, parentArgs: null, out _);
            default:
                return null;
        }
    }

    private static TypeDef? ResolveTypeRefOrSpecInModule(ITypeDefOrRef? tdor, ModuleDef module) =>
        tdor switch
        {
            TypeDef td when td.Module == module => td,
            TypeRef tr => ResolveTypeRefInModule(tr, module),
            TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } =>
                ResolveTypeRefOrSpecInModule(generic.TypeDefOrRef, module),
            TypeSpec { TypeSig: ClassOrValueTypeSig plain } =>
                ResolveTypeRefOrSpecInModule(plain.TypeDefOrRef, module),
            _ => null
        };

    private static TypeDef? ResolveTypeRefInModule(TypeRef tr, ModuleDef module)
    {
        if (tr.ResolutionScope is TypeRef enclosingRef)
        {
            var enclosing = ResolveTypeRefInModule(enclosingRef, module);
            if (enclosing is null)
                return null;

            foreach (var nested in enclosing.NestedTypes)
            {
                if (nested.Name == tr.Name)
                    return nested;
            }

            return null;
        }

        if (tr.ResolutionScope != module)
        {
            var refAsm = tr.DefinitionAssembly?.Name?.String;
            var modAsm = module.Assembly?.Name?.String;
            if (string.IsNullOrEmpty(refAsm) ||
                string.IsNullOrEmpty(modAsm) ||
                !string.Equals(refAsm, modAsm, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return FindTypeInModule(module, tr.Namespace, tr.Name);
    }

    private static TypeDef? FindTypeInModule(ModuleDef module, UTF8String? ns, UTF8String? name)
    {
        foreach (var type in module.Types)
        {
            if (type.Name == name && type.Namespace == ns)
                return type;
        }

        return null;
    }

    private static MethodDef? ResolveMethodInModule(IMethod? method, ModuleDef module)
    {
        switch (method)
        {
            case MethodDef md when md.Module == module:
                return md;
            case MemberRef mr:
                var targetType = ResolveTypeRefOrSpecInModule(mr.Class as ITypeDefOrRef, module);
                if (targetType is null)
                    return null;

                var comparer = new SigComparer();
                var targetSig = mr.MethodSig is null ? null : NormalizeMethodSigForComparison(mr.MethodSig);
                foreach (var (ancType, ancArgs) in TypeAndBasesInModule(targetType, module))
                {
                    foreach (var candidate in ancType.Methods)
                    {
                        if (candidate.Name != mr.Name)
                            continue;
                        if (targetSig is null || candidate.MethodSig is null)
                            return candidate;

                        var candidateSig = ancArgs is null
                            ? NormalizeMethodSigForComparison(candidate.MethodSig)
                            : ObfuscatorHelpers.SubstituteMethodArgs(candidate.MethodSig, ancArgs);
                        if (comparer.Equals(candidateSig, targetSig))
                            return candidate;
                    }
                }
                return null;
            default:
                return null;
        }
    }

    private static MethodSig NormalizeMethodSigForComparison(MethodSig sig) =>
        sig.ParamsAfterSentinel is null
            ? sig
            : new MethodSig(sig.CallingConvention, sig.GenParamCount, sig.RetType, sig.Params);

    private static bool HasInternalsVisibleTo(ModuleDef module) =>
        module.Assembly?.CustomAttributes.Any(static a =>
            string.Equals(a.TypeFullName, "System.Runtime.CompilerServices.InternalsVisibleToAttribute", StringComparison.Ordinal)) == true;

    private static bool IsInternallyVisibleType(TypeDef type)
    {
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            if (current.IsNestedPrivate)
                return false;
        }

        return true;
    }

    private static bool IsInternallyVisibleMethod(MethodDef method) =>
        !method.IsPrivate &&
        method.DeclaringType is not null &&
        IsInternallyVisibleType(method.DeclaringType);

    private static IEnumerable<(TypeDef Type, IList<TypeSig>? TypeArguments)> TypeAndBasesInModule(
        TypeDef start,
        ModuleDef module)
    {
        var seen = new HashSet<TypeDef>();
        IList<TypeSig>? arguments = null;
        for (var type = start; type is not null && seen.Add(type);)
        {
            yield return (type, arguments);

            var baseRef = type.BaseType;
            var next = ResolveTypeRefOrSpecInModule(baseRef, module);
            if (baseRef is TypeSpec { TypeSig: GenericInstSig instantiation })
            {
                arguments = arguments is null
                    ? instantiation.GenericArguments
                    : instantiation.GenericArguments.Select(a => ObfuscatorHelpers.SubstituteTypeArgs(a, arguments)!).ToList();
            }
            else
            {
                arguments = null;
            }

            type = next;
        }
    }
}
