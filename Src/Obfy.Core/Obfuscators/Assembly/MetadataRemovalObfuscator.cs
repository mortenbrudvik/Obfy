using System.Text;
using dnlib.DotNet;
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
        settings.Metadata.StripAssemblyMetadata;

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
                stats.MetadataItemsRemoved += RemoveDebugInfo(module);
            }

            if (settings.RemoveAttributes)
            {
                stats.MetadataItemsRemoved += RemoveAttributes(module, context);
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

            _logger.LogInformation("Removed {Count} metadata items", stats.MetadataItemsRemoved);

            return Task.FromResult(ObfuscationResult.Successful(stats));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Metadata removal failed ({ExceptionType})", ex.GetType().Name);
            return Task.FromResult(ObfuscationResult.Failed($"Metadata removal failed: {ex.Message}", ex));
        }
    }

    private int RemoveDebugInfo(ModuleDef module)
    {
        var count = 0;

        // Compiler-built assemblies store DebuggableAttribute on the assembly, not the module.
        count += RemoveDebuggableAttributes(module.CustomAttributes);
        if (module.Assembly != null)
            count += RemoveDebuggableAttributes(module.Assembly.CustomAttributes);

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
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute",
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

    private int RemoveAttributes(ModuleDef module, PipelineContext context)
    {
        var count = 0;
        var exclusions = context.Settings.Exclusions;
        // NOTE: CompilationRelaxationsAttribute (e.g. NoStringInterning) and
        // RuntimeCompatibilityAttribute (WrapNonExceptionThrows) are intentionally NOT removed.
        // Stripping them alters runtime throw-wrapping / string-interning behavior for little
        // obfuscation gain.

        // Remove from module and assembly
        count += RemoveAttributesFrom(module.CustomAttributes, RemovableAttributes, exclusions);
        count += RemoveAttributesFrom(module.Assembly?.CustomAttributes, RemovableAttributes, exclusions);

        // Remove from types and members
        foreach (var type in module.GetTypes())
        {
            if (!ObfuscationAttributeRules.AllowType(type, context.Settings, ObfuscationFeature.All, context.Warnings))
                continue;

            var typeInScope = ObfuscationAttributeRules.MatchesInclusions(type, null, context.Settings.Inclusions);

            if (typeInScope && !ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.All, context.Warnings))
            {
                count += RemoveAttributesFrom(type.CustomAttributes, RemovableAttributes, exclusions);

                foreach (var genericParam in type.GenericParameters)
                {
                    count += RemoveAttributesFrom(genericParam.CustomAttributes, RemovableAttributes, exclusions);
                }
            }

            foreach (var method in type.Methods)
            {
                if (!ObfuscationAttributeRules.AllowMethod(method, context.Settings, ObfuscationFeature.All, context.Warnings))
                    continue;

                count += RemoveAttributesFrom(method.CustomAttributes, RemovableAttributes, exclusions);

                foreach (var genericParam in method.GenericParameters)
                {
                    count += RemoveAttributesFrom(genericParam.CustomAttributes, RemovableAttributes, exclusions);
                }

                // Walk ParamDefs (includes Sequence == 0 return parameter as well as argument parameters).
                foreach (var paramDef in method.ParamDefs)
                {
                    count += RemoveAttributesFrom(paramDef.CustomAttributes, RemovableAttributes, exclusions);
                }
            }

            if (!typeInScope)
                continue;

            foreach (var field in type.Fields)
            {
                if (ObfuscationAttributeRules.IsExcluded(field, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscatorHelpers.HasExcludedAttribute(field, exclusions))
                    continue;

                count += RemoveAttributesFrom(field.CustomAttributes, RemovableAttributes, exclusions);
            }

            foreach (var property in type.Properties)
            {
                if (ObfuscationAttributeRules.IsExcluded(property, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscatorHelpers.HasExcludedAttribute(property, exclusions))
                    continue;

                count += RemoveAttributesFrom(property.CustomAttributes, RemovableAttributes, exclusions);
            }

            foreach (var evt in type.Events)
            {
                if (ObfuscationAttributeRules.IsExcluded(evt, ObfuscationFeature.All, context.Warnings) ||
                    ObfuscatorHelpers.HasExcludedAttribute(evt, exclusions))
                    continue;

                count += RemoveAttributesFrom(evt.CustomAttributes, RemovableAttributes, exclusions);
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
}
