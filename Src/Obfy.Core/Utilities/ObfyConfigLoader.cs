using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Result of parsing an <c>obfy.json</c> configuration file: normalized settings, any unknown keys
/// ignored by deserialization, and whether the file explicitly specified any preset-governed section.
/// </summary>
public sealed record ObfyConfigLoadResult(
    ObfySettings Settings,
    IReadOnlyList<string> UnknownKeys,
    bool HasPresetSections);

/// <summary>
/// Shared configuration loading and normalization for both the CLI and the desktop app.
/// Handles camelCase/case-insensitive JSON reading, null-section normalization, preset-only
/// <see cref="ObfySettings.ApplyLevel"/> expansion, duplicate-key rejection, and unknown-key detection.
/// </summary>
public static class ObfyConfigLoader
{
    private const string SchemaKey = "$schema";

    private static readonly HashSet<string> KnownKeys = new(
        typeof(ObfySettings).GetProperties().Select(static p => p.Name).Append(SchemaKey),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> PresetSections = new(
    [
        nameof(ObfySettings.StringEncryption),
        nameof(ObfySettings.ControlFlow),
        nameof(ObfySettings.SymbolRenaming),
        nameof(ObfySettings.Protection),
        nameof(ObfySettings.Metadata),
        nameof(ObfySettings.ResourceEncryption),
        nameof(ObfySettings.ConstantEncryption),
        nameof(ObfySettings.Virtualization),
        nameof(ObfySettings.Packing),
        nameof(ObfySettings.Incremental)
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads and parses an <c>obfy.json</c> file from disk.
    /// </summary>
    public static async Task<ObfyConfigLoadResult> LoadFromFileAsync(
        string path,
        bool requireKnownKey = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return LoadFromJson(json, requireKnownKey);
    }

    /// <summary>
    /// Parses <paramref name="json"/> into normalized <see cref="ObfySettings"/>.
    /// Rejects non-object roots and case-insensitive duplicate keys at any depth; when
    /// <paramref name="requireKnownKey"/> is true, also rejects non-empty JSON objects containing
    /// none of Obfy's top-level settings names.
    /// When the file declares a non-Custom level (<see cref="ObfuscationLevel.Minimal"/>,
    /// <see cref="ObfuscationLevel.Standard"/>, or <see cref="ObfuscationLevel.Aggressive"/>),
    /// omitted properties inherit that preset by deep-merging onto <see cref="ObfySettings.ForLevel"/>.
    /// </summary>
    public static ObfyConfigLoadResult LoadFromJson(string json, bool requireKnownKey = true)
    {
        ArgumentNullException.ThrowIfNull(json);

        using (var doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("Configuration does not contain a JSON object.");

            ValidateNoDuplicateKeys(doc.RootElement, prefix: "");
        }

        if (JsonNode.Parse(json) is not JsonObject root)
            throw new JsonException("Configuration does not contain a JSON object.");

        if (requireKnownKey && root.Count > 0 && !root.Any(static p => KnownKeys.Contains(p.Key)))
        {
            throw new JsonException(
                "Configuration is not an Obfy configuration: it has none of the settings an Obfy configuration holds.");
        }

        var hasPresetSections = root.Any(static p => PresetSections.Contains(p.Key));

        var effectiveRoot = root;
        if (TryGetDeclaredPresetLevel(root, out var declaredLevel))
        {
            var baseline = JsonSerializer.SerializeToNode(
                ObfySettings.ForLevel(declaredLevel),
                ObfyConfigSerializer.WriteOptions)!.AsObject();
            DeepMerge(baseline, root);
            effectiveRoot = baseline;
        }

        var settings = effectiveRoot.Deserialize<ObfySettings>(ObfyConfigSerializer.ReadOptions)
            ?? throw new JsonException("Configuration deserialized to null.");

        Normalize(settings);

        var unknownKeys = ConfigKeyValidator.FindUnknownKeys(json);
        return new ObfyConfigLoadResult(settings, unknownKeys, hasPresetSections);
    }

    /// <summary>
    /// Fills any nested section or <see cref="List{T}"/> property set to <see langword="null"/> in JSON
    /// with its default instance and ensures <see cref="PackingSettings.Rid"/> defaults to <c>win-x64</c>.
    /// </summary>
    public static void Normalize(ObfySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        FillNullObjectSections(settings);
        if (string.IsNullOrWhiteSpace(settings.Packing.Rid))
            settings.Packing.Rid = "win-x64";
        if (string.IsNullOrWhiteSpace(settings.Packing.HostPath))
            settings.Packing.HostPath = null;
        if (string.IsNullOrWhiteSpace(settings.Packing.RuntimeRoot))
            settings.Packing.RuntimeRoot = null;
        if (string.IsNullOrWhiteSpace(settings.Protection.Rasp.DebugCallback))
            settings.Protection.Rasp.DebugCallback = null;
        if (string.IsNullOrWhiteSpace(settings.Protection.Rasp.TamperCallback))
            settings.Protection.Rasp.TamperCallback = null;
        if (string.IsNullOrWhiteSpace(settings.Protection.Rasp.ExpirationCallback))
            settings.Protection.Rasp.ExpirationCallback = null;
        if (string.IsNullOrWhiteSpace(settings.Protection.Rasp.ExpirationWarningCallback))
            settings.Protection.Rasp.ExpirationWarningCallback = null;
        if (string.IsNullOrWhiteSpace(settings.Protection.Rasp.ExpirationDateUtc))
            settings.Protection.Rasp.ExpirationDateUtc = null;
        if (string.IsNullOrWhiteSpace(settings.Seed))
            settings.Seed = null;
        else
            settings.Reproducible = true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="settings"/> declares a preset level
    /// (<see cref="ObfuscationLevel.Minimal"/>, <see cref="ObfuscationLevel.Standard"/>, or
    /// <see cref="ObfuscationLevel.Aggressive"/>) whose <see cref="ObfySettings.ApplyLevel"/> flags
    /// differ from the current property values on <paramref name="settings"/>.
    /// </summary>
    public static bool DiffersFromPreset(ObfySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Enum.IsDefined(settings.Level) || settings.Level == ObfuscationLevel.Custom)
            return false;

        var normalized = settings.Clone();
        Normalize(normalized);

        var preset = ObfySettings.ForLevel(normalized.Level);

        return normalized.StringEncryption.Enabled != preset.StringEncryption.Enabled
            || normalized.StringEncryption.InlineStrings != preset.StringEncryption.InlineStrings
            || normalized.StringEncryption.CacheStrings != preset.StringEncryption.CacheStrings
            || normalized.StringEncryption.UnmanagedStrings != preset.StringEncryption.UnmanagedStrings
            || normalized.ControlFlow.Enabled != preset.ControlFlow.Enabled
            || normalized.ControlFlow.Mode != preset.ControlFlow.Mode
            || normalized.ControlFlow.Intensity != preset.ControlFlow.Intensity
            || normalized.ControlFlow.OutlineMethods != preset.ControlFlow.OutlineMethods
            || normalized.SymbolRenaming.Enabled != preset.SymbolRenaming.Enabled
            || normalized.SymbolRenaming.OverloadInduction != preset.SymbolRenaming.OverloadInduction
            || normalized.SymbolRenaming.RenameEntryPoint != preset.SymbolRenaming.RenameEntryPoint
            || normalized.SymbolRenaming.RenameInternalVirtuals != preset.SymbolRenaming.RenameInternalVirtuals
            || normalized.SymbolRenaming.RewriteXaml != preset.SymbolRenaming.RewriteXaml
            || normalized.Protection.AntiDebug != preset.Protection.AntiDebug
            || normalized.Protection.AntiDebugStealth != preset.Protection.AntiDebugStealth
            || normalized.Protection.AntiTamper.Enabled != preset.Protection.AntiTamper.Enabled
            || normalized.Protection.AntiTamper.VerifyInMemoryIl != preset.Protection.AntiTamper.VerifyInMemoryIl
            || normalized.Protection.AntiDecompiler.Enabled != preset.Protection.AntiDecompiler.Enabled
            || normalized.Protection.AntiDump != preset.Protection.AntiDump
            || normalized.Protection.ReferenceProxy != preset.Protection.ReferenceProxy
            || normalized.Protection.ProxyExternalCalls != preset.Protection.ProxyExternalCalls
            || normalized.Protection.MethodEncryption != preset.Protection.MethodEncryption
            || normalized.Protection.LazyMethodEncryption != preset.Protection.LazyMethodEncryption
            || normalized.Protection.JitHookMethodEncryption != preset.Protection.JitHookMethodEncryption
            || normalized.Protection.AntiMetadataAnalysis != preset.Protection.AntiMetadataAnalysis
            || normalized.Protection.NativeOffload != preset.Protection.NativeOffload
            || normalized.Protection.NativeOffloadAbi != preset.Protection.NativeOffloadAbi
            || normalized.Protection.NativeOffloadTargetMode != preset.Protection.NativeOffloadTargetMode
            || normalized.Protection.MethodEncryptionTargetMode != preset.Protection.MethodEncryptionTargetMode
            || !string.Equals(normalized.Protection.Rasp.DebugCallback, preset.Protection.Rasp.DebugCallback, StringComparison.Ordinal)
            || !string.Equals(normalized.Protection.Rasp.TamperCallback, preset.Protection.Rasp.TamperCallback, StringComparison.Ordinal)
            || !string.Equals(normalized.Protection.Rasp.ExpirationCallback, preset.Protection.Rasp.ExpirationCallback, StringComparison.Ordinal)
            || !string.Equals(normalized.Protection.Rasp.ExpirationWarningCallback, preset.Protection.Rasp.ExpirationWarningCallback, StringComparison.Ordinal)
            || normalized.Protection.Rasp.SuppressDefaultAction != preset.Protection.Rasp.SuppressDefaultAction
            || !string.Equals(normalized.Protection.Rasp.ExpirationDateUtc, preset.Protection.Rasp.ExpirationDateUtc, StringComparison.Ordinal)
            || normalized.Protection.Rasp.ExpirationWarningDays != preset.Protection.Rasp.ExpirationWarningDays
            || normalized.Protection.Rasp.CheckExpirationAtEntryPoint != preset.Protection.Rasp.CheckExpirationAtEntryPoint
            || normalized.Protection.Rasp.CheckExpirationAtModuleInitializer != preset.Protection.Rasp.CheckExpirationAtModuleInitializer
            || normalized.Protection.Rasp.CheckClockRollback != preset.Protection.Rasp.CheckClockRollback
            || normalized.Protection.Rasp.EnableMobileRasp != preset.Protection.Rasp.EnableMobileRasp
            || normalized.Metadata.RemoveDebugInfo != preset.Metadata.RemoveDebugInfo
            || normalized.Metadata.RemoveAttributes != preset.Metadata.RemoveAttributes
            || normalized.Metadata.StripAssemblyMetadata != preset.Metadata.StripAssemblyMetadata
            || normalized.Metadata.StripParameterNames != preset.Metadata.StripParameterNames
            || normalized.Metadata.PruneUnusedMetadata != preset.Metadata.PruneUnusedMetadata
            || normalized.Metadata.StripNullabilityAttributes != preset.Metadata.StripNullabilityAttributes
            || normalized.Metadata.EmitPrivatePdb != preset.Metadata.EmitPrivatePdb
            || !string.Equals(normalized.Metadata.PrivatePdbDirectory, preset.Metadata.PrivatePdbDirectory, StringComparison.Ordinal)
            || normalized.Metadata.StripObfyAttributes != preset.Metadata.StripObfyAttributes
            || normalized.ResourceEncryption.Enabled != preset.ResourceEncryption.Enabled
            || normalized.ConstantEncryption.Enabled != preset.ConstantEncryption.Enabled
            || normalized.ConstantEncryption.Algorithm != preset.ConstantEncryption.Algorithm
            || normalized.ConstantEncryption.EnableMbaExpressions != preset.ConstantEncryption.EnableMbaExpressions
            || normalized.Virtualization.Enabled != preset.Virtualization.Enabled
            || normalized.Virtualization.VmInstances != preset.Virtualization.VmInstances
            || normalized.Virtualization.NativeVm != preset.Virtualization.NativeVm
            || normalized.Virtualization.TargetMode != preset.Virtualization.TargetMode
            || normalized.Packing.Enabled != preset.Packing.Enabled
            || !string.Equals(normalized.Packing.HostPath, preset.Packing.HostPath, StringComparison.Ordinal)
            || normalized.Packing.SelfContained != preset.Packing.SelfContained
            || normalized.Packing.SingleFileBundle != preset.Packing.SingleFileBundle
            || normalized.Packing.PolymorphicKeySchedule != preset.Packing.PolymorphicKeySchedule
            || !string.Equals(normalized.Packing.RuntimeRoot, preset.Packing.RuntimeRoot, StringComparison.Ordinal)
            || normalized.Incremental.Enabled != preset.Incremental.Enabled;
    }

    private static void ValidateNoDuplicateKeys(JsonElement element, string prefix)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                var path = prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}";
                if (!seen.Add(property.Name))
                    throw new ArgumentException($"Duplicate configuration key '{path}'.");

                ValidateNoDuplicateKeys(property.Value, path);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
            {
                ValidateNoDuplicateKeys(item, $"{prefix}[{index}]");
                index++;
            }
        }
    }

    private static bool TryGetDeclaredPresetLevel(JsonObject root, out ObfuscationLevel level)
    {
        foreach (var (key, value) in root)
        {
            if (!string.Equals(key, nameof(ObfySettings.Level), StringComparison.OrdinalIgnoreCase))
                continue;

            if (value is null)
            {
                level = default;
                return false;
            }

            var parsed = value.Deserialize<ObfuscationLevel>(ObfyConfigSerializer.ReadOptions);
            if (Enum.IsDefined(parsed) && parsed != ObfuscationLevel.Custom)
            {
                level = parsed;
                return true;
            }

            level = default;
            return false;
        }

        level = default;
        return false;
    }

    private static void DeepMerge(JsonObject target, JsonObject source)
    {
        foreach (var (sourceKey, sourceValue) in source)
        {
            var matchedKey = FindKeyIgnoreCase(target, sourceKey);
            if (matchedKey is not null
                && target[matchedKey] is JsonObject targetObject
                && sourceValue is JsonObject sourceObject)
            {
                DeepMerge(targetObject, sourceObject);
                continue;
            }

            if (matchedKey is not null && !string.Equals(matchedKey, sourceKey, StringComparison.Ordinal))
                target.Remove(matchedKey);

            target[sourceKey] = sourceValue?.DeepClone();
        }
    }

    private static string? FindKeyIgnoreCase(JsonObject obj, string key)
    {
        foreach (var (existingKey, _) in obj)
        {
            if (string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase))
                return existingKey;
        }

        return null;
    }

    private static void FillNullObjectSections(object instance)
    {
        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var type = property.PropertyType;
            if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length != 0)
                continue;

            var isList = type == typeof(List<string>);
            var isSection = type.IsClass && type != typeof(string) && !isList
                && !typeof(IEnumerable).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null;
            if (!isList && !isSection)
                continue;

            var value = property.GetValue(instance);
            if (value is null)
            {
                value = Activator.CreateInstance(type);
                property.SetValue(instance, value);
            }

            if (isSection)
                FillNullObjectSections(value!);
        }
    }
}
