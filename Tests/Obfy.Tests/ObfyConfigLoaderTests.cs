using System.Text.Json;
using Obfy.Core.Models;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public sealed class ObfyConfigLoaderTests
{
    [Fact]
    public void LoadFromJson_PresetOnlyAggressive_AppliesAggressivePresetFlagsAndKeepsLevel()
    {
        var result = ObfyConfigLoader.LoadFromJson("""{ "level": "Aggressive" }""");

        result.HasPresetSections.ShouldBeFalse();
        result.UnknownKeys.ShouldBeEmpty();
        result.Settings.Level.ShouldBe(ObfuscationLevel.Aggressive);
        result.Settings.ControlFlow.Enabled.ShouldBeTrue();
        result.Settings.ControlFlow.Intensity.ShouldBe(80);
        result.Settings.Protection.AntiDebug.ShouldBeTrue();
        result.Settings.Protection.AntiTamper.Enabled.ShouldBeTrue();
        result.Settings.Protection.AntiDecompiler.Enabled.ShouldBeTrue();
        result.Settings.Protection.AntiDump.ShouldBeTrue();
        result.Settings.Protection.ReferenceProxy.ShouldBeTrue();
        result.Settings.Protection.MethodEncryption.ShouldBeTrue();
        result.Settings.ResourceEncryption.Enabled.ShouldBeTrue();
        result.Settings.ConstantEncryption.Enabled.ShouldBeTrue();
        result.Settings.Virtualization.Enabled.ShouldBeFalse();
        result.Settings.Packing.Enabled.ShouldBeFalse();
        result.Settings.Incremental.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void LoadFromJson_PresetWithSection_InheritsDeclaredPresetForOmittedSections_WithoutClobberingSection()
    {
        var result = ObfyConfigLoader.LoadFromJson("""{ "level": "Aggressive", "stringEncryption": { "enabled": false } }""");

        result.HasPresetSections.ShouldBeTrue();
        result.Settings.Level.ShouldBe(ObfuscationLevel.Aggressive);
        result.Settings.StringEncryption.Enabled.ShouldBeFalse();
        result.Settings.ControlFlow.Enabled.ShouldBeTrue();
        result.Settings.ControlFlow.Intensity.ShouldBe(80);
        result.Settings.Protection.AntiDebug.ShouldBeTrue();
        result.Settings.Protection.AntiTamper.Enabled.ShouldBeTrue();
        result.Settings.ResourceEncryption.Enabled.ShouldBeTrue();
        result.Settings.ConstantEncryption.Enabled.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(result.Settings).ShouldBeTrue();
    }

    [Fact]
    public void LoadFromJson_PartialMinimalWithPreservePublicApi_InheritsMinimalPresetAndMatchesPreset()
    {
        var result = ObfyConfigLoader.LoadFromJson("""{ "level": "Minimal", "symbolRenaming": { "preservePublicApi": true } }""");

        result.Settings.Level.ShouldBe(ObfuscationLevel.Minimal);
        result.Settings.StringEncryption.Enabled.ShouldBeFalse();
        result.Settings.Metadata.RemoveAttributes.ShouldBeFalse();
        result.Settings.SymbolRenaming.Enabled.ShouldBeTrue();
        result.Settings.SymbolRenaming.PreservePublicApi.ShouldBeTrue();
        ObfyConfigLoader.DiffersFromPreset(result.Settings).ShouldBeFalse();
    }

    [Fact]
    public void LoadFromJson_PartialPresetMerge_MatchesNestedKeysCaseInsensitively_AndReplacesArraysAndExplicitNulls()
    {
        var result = ObfyConfigLoader.LoadFromJson("""
            {
              "LEVEL": "aggressive",
              "CONTROLFLOW": { "INTENSITY": 90 },
              "PROTECTION": { "antiTamper": null },
              "exclusions": { "attributes": ["CustomAttr"] }
            }
            """);

        result.Settings.Level.ShouldBe(ObfuscationLevel.Aggressive);
        result.Settings.ControlFlow.Enabled.ShouldBeTrue();
        result.Settings.ControlFlow.Intensity.ShouldBe(90);
        result.Settings.Protection.AntiDebug.ShouldBeTrue();
        result.Settings.Protection.AntiTamper.ShouldNotBeNull();
        result.Settings.Protection.AntiTamper.Enabled.ShouldBeFalse();
        result.Settings.ResourceEncryption.Enabled.ShouldBeTrue();
        result.Settings.Exclusions.Attributes.ShouldBe(["CustomAttr"]);
        ObfyConfigLoader.DiffersFromPreset(result.Settings).ShouldBeTrue();
    }

    [Fact]
    public void LoadFromJson_NullSectionsAndBlankRid_AreNormalized()
    {
        var result = ObfyConfigLoader.LoadFromJson("""
            {
              "watermark": null,
              "signing": null,
              "exclusions": null,
              "packing": { "rid": "  " }
            }
            """);

        result.Settings.Watermark.ShouldNotBeNull();
        result.Settings.Signing.ShouldNotBeNull();
        result.Settings.Exclusions.ShouldNotBeNull();
        result.Settings.Exclusions.Namespaces.ShouldNotBeNull();
        result.Settings.Packing.Rid.ShouldBe("win-x64");
    }

    [Fact]
    public void LoadFromJson_RejectsNonObjectDuplicateKeysAndForeignObjectsWhenRequired()
    {
        Should.Throw<JsonException>(() => ObfyConfigLoader.LoadFromJson("[1, 2, 3]"));
        Should.Throw<JsonException>(() => ObfyConfigLoader.LoadFromJson("null"));
        Should.Throw<ArgumentException>(() => ObfyConfigLoader.LoadFromJson("""{ "level": "Minimal", "level": "Standard" }"""));
        Should.Throw<ArgumentException>(() => ObfyConfigLoader.LoadFromJson("""{ "level": "Minimal", "LEVEL": "Standard" }"""));
        Should.Throw<ArgumentException>(() => ObfyConfigLoader.LoadFromJson("""{ "protection": { "antiDebug": true, "AntiDebug": false } }"""));
        Should.Throw<ArgumentException>(() => ObfyConfigLoader.LoadFromJson("""{ "protection": { "antiTamper": { "enabled": true, "Enabled": false } } }"""));
        Should.Throw<ArgumentException>(() => ObfyConfigLoader.LoadFromJson("""{ "items": [ { "a": 1, "A": 2 } ] }""", requireKnownKey: false));
        Should.Throw<JsonException>(() => ObfyConfigLoader.LoadFromJson("""{ "name": "pkg", "version": "1.0.0" }""", requireKnownKey: true));

        var lenient = ObfyConfigLoader.LoadFromJson("""{ "bogusFlag": true }""", requireKnownKey: false);
        lenient.UnknownKeys.ShouldBe(["bogusFlag"]);
    }

    [Fact]
    public void DiffersFromPreset_ReturnsFalseForMatchingPreset_AndTrueWhenFlagDiffers()
    {
        var standard = ObfySettings.ForLevel(ObfuscationLevel.Standard);
        ObfyConfigLoader.DiffersFromPreset(standard).ShouldBeFalse();

        standard.ControlFlow.Enabled = true;
        ObfyConfigLoader.DiffersFromPreset(standard).ShouldBeTrue();

        standard.Level = ObfuscationLevel.Custom;
        ObfyConfigLoader.DiffersFromPreset(standard).ShouldBeFalse();
    }

    [Fact]
    public void DiffersFromPreset_NullSections_DoesNotThrowValidationException()
    {
        var standard = ObfySettings.ForLevel(ObfuscationLevel.Standard);
        typeof(ObfySettings).GetProperty(nameof(ObfySettings.Protection))!.SetValue(standard, null);
        Should.NotThrow(() => ObfyConfigLoader.DiffersFromPreset(standard)).ShouldBeFalse();

        var aggressive = ObfySettings.ForLevel(ObfuscationLevel.Aggressive);
        typeof(ObfySettings).GetProperty(nameof(ObfySettings.Protection))!.SetValue(aggressive, null);
        Should.NotThrow(() => ObfyConfigLoader.DiffersFromPreset(aggressive)).ShouldBeTrue();
    }

    [Fact]
    public void Serialize_IncludesSchemaWhenRequested_AndOmitsWhenExcluded()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Minimal);

        var withSchema = ObfyConfigSerializer.Serialize(settings, includeSchema: true);
        var withoutSchema = ObfyConfigSerializer.Serialize(settings, includeSchema: false);

        using (var doc = JsonDocument.Parse(withSchema))
            doc.RootElement.GetProperty("$schema").GetString().ShouldBe(ObfyConfigSerializer.SchemaUrl);

        using (var doc = JsonDocument.Parse(withoutSchema))
            doc.RootElement.TryGetProperty("$schema", out _).ShouldBeFalse();
    }
}
