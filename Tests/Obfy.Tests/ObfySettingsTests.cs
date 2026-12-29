using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using Obfy.Core.Models;
using Shouldly;

namespace Obfy.Tests;

public class ObfySettingsTests
{
    [Fact]
    public void ForLevel_Minimal_DisablesStringEncryptionAndControlFlow()
    {
        // Act
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Minimal);

        // Assert
        settings.StringEncryption.Enabled.ShouldBeFalse();
        settings.ControlFlow.Enabled.ShouldBeFalse();
        settings.SymbolRenaming.Enabled.ShouldBeTrue();
        settings.Protection.AntiDebug.ShouldBeFalse();
        settings.Packing.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ForLevel_Minimal_AlsoRemovesDebugInfo_SoItsDescriptionMustNotSayRenamingOnly()
    {
        ObfySettings.ForLevel(ObfuscationLevel.Minimal).Metadata.RemoveDebugInfo.ShouldBeTrue();

        var description = typeof(ObfuscationLevel).GetField(nameof(ObfuscationLevel.Minimal))!
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
            .Cast<System.ComponentModel.DescriptionAttribute>()
            .Single().Description;
        description.ShouldContain("debug information");
        description.ToLowerInvariant().ShouldNotContain("only");
    }

    [Fact]
    public void ForLevel_Standard_EnablesStringEncryptionAndRenaming()
    {
        // Act
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Standard);

        // Assert
        settings.StringEncryption.Enabled.ShouldBeTrue();
        settings.ControlFlow.Enabled.ShouldBeFalse();
        settings.SymbolRenaming.Enabled.ShouldBeTrue();
        settings.Metadata.RemoveDebugInfo.ShouldBeTrue();
        settings.Packing.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ForLevel_Aggressive_EnablesAllProtections()
    {
        // Act
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Aggressive);

        // Assert
        settings.StringEncryption.Enabled.ShouldBeTrue();
        settings.ControlFlow.Enabled.ShouldBeTrue();
        settings.ControlFlow.Intensity.ShouldBe(80);
        settings.SymbolRenaming.Enabled.ShouldBeTrue();
        settings.Protection.AntiDebug.ShouldBeTrue();
        settings.Protection.AntiTamper.Enabled.ShouldBeTrue();
        settings.Protection.AntiDump.ShouldBeTrue();
        settings.Protection.ReferenceProxy.ShouldBeTrue();
        settings.Protection.MethodEncryption.ShouldBeTrue();
        settings.RuntimeProfile.ShouldBe(RuntimeProfile.Default);
        settings.Packing.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ForLevel_Custom_PreservesDefaults()
    {
        // Arrange
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            SymbolRenaming = { Enabled = true }
        };

        // Act
        settings.ApplyLevel();

        // Assert - Custom level should not change settings
        settings.StringEncryption.Enabled.ShouldBeFalse();
        settings.SymbolRenaming.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void DefaultSettings_HasReasonableDefaults()
    {
        // Act
        var settings = new ObfySettings();

        // Assert
        settings.Level.ShouldBe(ObfuscationLevel.Standard);
        settings.StringEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Aes256);
        settings.StringEncryption.MinStringLength.ShouldBe(3);
        settings.ControlFlow.Intensity.ShouldBe(50);
        settings.SymbolRenaming.Mode.ShouldBe(NamingMode.Unreadable);
        settings.ControlFlow.Enabled.ShouldBeFalse();
        settings.Protection.AntiDebug.ShouldBeFalse();
        settings.Protection.AntiDecompiler.AddDecoyAttributes.ShouldBeTrue();
        settings.Watermark.Enabled.ShouldBeFalse();
        settings.Exclusions.Attributes.ShouldContain("JsonPropertyNameAttribute");
        settings.Exclusions.Attributes.ShouldContain("JsonPropertyAttribute");
        settings.Exclusions.Attributes.ShouldContain("XmlElementAttribute");
        settings.Exclusions.Attributes.ShouldContain("XmlAttributeAttribute");
        settings.SymbolRenaming.PreserveXaml.ShouldBeFalse();
        settings.Packing.Enabled.ShouldBeFalse();
        settings.Packing.Rid.ShouldBe("win-x64");
    }

    [Fact]
    public void ApplyLevel_Minimal_DisablesAggressiveProtections()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Aggressive);
        settings.Level = ObfuscationLevel.Minimal;
        settings.ApplyLevel();

        settings.Protection.AntiTamper.Enabled.ShouldBeFalse();
        settings.Protection.AntiDecompiler.Enabled.ShouldBeFalse();
        settings.ResourceEncryption.Enabled.ShouldBeFalse();
        settings.ConstantEncryption.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ApplyLevel_StandardAfterAggressive_ResetsNonPresetFlags()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Aggressive);
        settings.ControlFlow.Mode = ControlFlowMode.OpaquePredicate;
        settings.Virtualization.Enabled = true;
        settings.Packing.Enabled = true;
        settings.Incremental.Enabled = true;

        settings.Level = ObfuscationLevel.Standard;
        settings.ApplyLevel();

        settings.ControlFlow.Enabled.ShouldBeFalse();
        settings.ControlFlow.Mode.ShouldBe(ControlFlowMode.Switch);
        settings.ControlFlow.Intensity.ShouldBe(50);
        settings.Virtualization.Enabled.ShouldBeFalse();
        settings.Packing.Enabled.ShouldBeFalse();
        settings.Incremental.Enabled.ShouldBeFalse();
        settings.Protection.MethodEncryption.ShouldBeFalse();
    }

    [Fact]
    public void ApplyLevel_Custom_DoesNotOverwriteFlags()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Standard);
        settings.Level = ObfuscationLevel.Custom;
        settings.ControlFlow.Enabled = true;

        settings.ApplyLevel();

        settings.ControlFlow.Enabled.ShouldBeTrue();
        settings.StringEncryption.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ForLevel_Standard_SetsRemoveAttributesAndResetsAlgorithm()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Aggressive);
        settings.ConstantEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);

        settings.Level = ObfuscationLevel.Standard;
        settings.ApplyLevel();

        settings.Metadata.RemoveAttributes.ShouldBeTrue();
        settings.ConstantEncryption.Enabled.ShouldBeFalse();
        settings.ConstantEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
    }

    [Fact]
    public void Validate_ThrowsOnOutOfRangeIntensity()
    {
        var settings = new ObfySettings { ControlFlow = { Intensity = 101 } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate());

        settings.ControlFlow.Intensity = -1;
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void Validate_ThrowsOnOutOfRangeMinStringLength(int length)
    {
        var settings = new ObfySettings { StringEncryption = { MinStringLength = length } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void Validate_ThrowsOnOutOfRangeJunkTypeCount(int count)
    {
        var settings = new ObfySettings { Protection = { AntiDecompiler = { JunkTypeCount = count } } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(21)]
    public void Validate_ThrowsOnOutOfRangeJunkMethodsPerType(int count)
    {
        var settings = new ObfySettings { Protection = { AntiDecompiler = { JunkMethodsPerType = count } } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    public void Validate_ThrowsOnOutOfRangeVirtualizationMaxMethods(int count)
    {
        var settings = new ObfySettings { Virtualization = { MaxMethods = count } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate());
    }

    [Fact]
    public void Validate_AcceptsDefaults()
    {
        new ObfySettings().Validate();
    }

    [Fact]
    public void Clone_IsDeepCopy_AndIndependentAfterApplyLevel()
    {
        var original = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false, MinStringLength = 7 }
        };

        var clone = original.Clone();
        clone.Level = ObfuscationLevel.Aggressive;
        clone.ApplyLevel();

        original.Level.ShouldBe(ObfuscationLevel.Custom);
        original.StringEncryption.Enabled.ShouldBeFalse();
        original.StringEncryption.MinStringLength.ShouldBe(7);

        clone.StringEncryption.Enabled.ShouldBeTrue();
        clone.ShouldNotBeSameAs(original);
        clone.StringEncryption.ShouldNotBeSameAs(original.StringEncryption);
    }

    [Fact]
    public void Validate_SigningEnabledWithoutKeyFile_Throws()
    {
        var settings = new ObfySettings { Signing = { Enabled = true } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate())
            .Message.ShouldContain("key file");
    }

    [Fact]
    public void Validate_PfxWithoutPasswordEnv_Throws()
    {
        var settings = new ObfySettings
        {
            Signing = { Enabled = true, KeyFile = "key.pfx" }
        };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate())
            .Message.ShouldContain("PasswordEnvironmentVariable");
    }

    [Fact]
    public void Clone_DoesNotSerializeHasAny_AndKeepsV15Settings()
    {
        var original = new ObfySettings
        {
            RuntimeProfile = RuntimeProfile.NativeAot,
            Signing = { Enabled = true, KeyFile = "a.snk" },
            Inclusions = { Methods = { "OnlyThis" } },
            SymbolRenaming = { PreserveXaml = true }
        };

        var clone = original.Clone();
        clone.RuntimeProfile.ShouldBe(RuntimeProfile.NativeAot);
        clone.Signing.Enabled.ShouldBeTrue();
        clone.Signing.KeyFile.ShouldBe("a.snk");
        clone.Inclusions.Methods.ShouldContain("OnlyThis");
        clone.SymbolRenaming.PreserveXaml.ShouldBeTrue();

        var json = System.Text.Json.JsonSerializer.Serialize(original, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        });
        json.ShouldNotContain("hasAny");
    }

    [Fact]
    public void ResourceEncryption_DefaultExcludeIncludesEmbeddedPrefix()
    {
        new ResourceEncryptionSettings().ExcludePatterns.ShouldContain("Obfy.Embedded.*");
        new ResourceEncryptionSettings().ExcludePatterns.ShouldContain("*.resources");
    }

    [Fact]
    public void Clone_KeepsDependencyEmbeddingAndProxyExternal()
    {
        var original = new ObfySettings
        {
            RuntimeProfile = RuntimeProfile.BlazorWasm,
            DependencyEmbedding =
            {
                Enabled = true,
                IncludePatterns = { "Lib*.dll" },
                ExcludePatterns = { "Skip.dll" }
            },
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true }
        };

        var clone = original.Clone();
        clone.RuntimeProfile.ShouldBe(RuntimeProfile.BlazorWasm);
        clone.DependencyEmbedding.Enabled.ShouldBeTrue();
        clone.DependencyEmbedding.IncludePatterns.ShouldContain("Lib*.dll");
        clone.DependencyEmbedding.ExcludePatterns.ShouldContain("Skip.dll");
        clone.Protection.ProxyExternalCalls.ShouldBeTrue();
    }

    [Fact]
    public void ApplyLevel_Standard_ClearsProxyExternalCalls()
    {
        var settings = new ObfySettings
        {
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true },
            Level = ObfuscationLevel.Standard
        };

        settings.ApplyLevel();

        settings.Protection.ReferenceProxy.ShouldBeFalse();
        settings.Protection.ProxyExternalCalls.ShouldBeFalse();
    }

    [Fact]
    public void Validate_NullCoalescesDependencyEmbeddingLists()
    {
        var settings = new ObfySettings();
        settings.DependencyEmbedding.IncludePatterns = null!;
        settings.DependencyEmbedding.ExcludePatterns = null!;

        settings.Validate();

        settings.DependencyEmbedding.IncludePatterns.ShouldNotBeNull();
        settings.DependencyEmbedding.ExcludePatterns.ShouldNotBeNull();
    }

    [Fact]
    public void Validate_WatermarkEnabledWithoutId_Throws()
    {
        var settings = new ObfySettings { Watermark = { Enabled = true } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate())
            .Message.ShouldContain("id");
    }

    [Fact]
    public void Validate_WatermarkEnabledWithWhitespaceId_Throws()
    {
        var settings = new ObfySettings { Watermark = { Enabled = true, Id = "  " } };
        Should.Throw<System.ComponentModel.DataAnnotations.ValidationException>(() => settings.Validate())
            .Message.ShouldContain("id");
    }

    [Fact]
    public void Clone_KeepsPacking()
    {
        var original = new ObfySettings { Packing = { Enabled = true } };

        var clone = original.Clone();

        clone.Packing.Enabled.ShouldBeTrue();
        clone.Packing.ShouldNotBeSameAs(original.Packing);
    }

    [Fact]
    public void Validate_PackingEnabledUnknownRid_Throws()
    {
        var settings = new ObfySettings { Packing = { Enabled = true, Rid = "freebsd-x64" } };
        Should.Throw<ValidationException>(() => settings.Validate())
            .Message.ShouldContain("rid");
    }

    [Fact]
    public void Clone_KeepsPackingRid()
    {
        var original = new ObfySettings { Packing = { Enabled = true, Rid = "portable" } };
        var clone = original.Clone();
        clone.Packing.Rid.ShouldBe("portable");
    }

    [Fact]
    public void Validate_PackingEnabledNullRid_TreatedAsWinX64()
    {
        var settings = new ObfySettings { Packing = { Enabled = true, Rid = null! } };
        settings.Validate(); // must not throw
        settings.Packing.IsNativeWin64.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("WIN-X64")]
    public void Validate_PackingEnabledEmptyOrIgnoreCaseWinX64_IsNative(string rid)
    {
        var settings = new ObfySettings { Packing = { Enabled = true, Rid = rid } };
        settings.Validate();
        settings.Packing.IsNativeWin64.ShouldBeTrue();
        settings.Packing.IsPortable.ShouldBeFalse();
    }

    [Fact]
    public void Validate_PackingEnabledPortableIgnoreCase_IsPortable()
    {
        var settings = new ObfySettings { Packing = { Enabled = true, Rid = "PORTABLE" } };
        settings.Validate();
        settings.Packing.IsPortable.ShouldBeTrue();
        settings.Packing.IsNativeWin64.ShouldBeFalse();
    }

    [Fact]
    public void Clone_KeepsWatermarkAndDecoyFlag()
    {
        var original = new ObfySettings
        {
            Watermark = { Enabled = true, Id = "customer-42" },
            Protection = { AntiDecompiler = { AddDecoyAttributes = false } }
        };

        var clone = original.Clone();
        clone.Watermark.Enabled.ShouldBeTrue();
        clone.Watermark.Id.ShouldBe("customer-42");
        clone.Protection.AntiDecompiler.AddDecoyAttributes.ShouldBeFalse();
        clone.Watermark.ShouldNotBeSameAs(original.Watermark);
    }

    [Fact]
    public void Validate_WatermarkDoesNotMutateId()
    {
        var settings = new ObfySettings { Watermark = { Enabled = true, Id = "  customer-42  " } };
        settings.Validate();
        settings.Watermark.Id.ShouldBe("  customer-42  ");
    }

    [Fact]
    public void Validate_PackingDisabledUnknownRid_Throws()
    {
        var settings = new ObfySettings { Packing = { Enabled = false, Rid = "freebsd-x64" } };
        Should.Throw<ValidationException>(() => settings.Validate())
            .Message.ShouldContain("rid");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_PackingDisabledNullOrBlankRid_Accepted(string? rid)
    {
        var settings = new ObfySettings { Packing = { Enabled = false, Rid = rid! } };
        Should.NotThrow(() => settings.Validate());
        settings.Packing.IsNativeWin64.ShouldBeTrue();
    }

    [Fact]
    public void ApplyLevel_DoesNotResetWatermark()
    {
        var settings = new ObfySettings
        {
            Watermark = { Enabled = true, Id = "keep-me" },
            Level = ObfuscationLevel.Aggressive
        };
        settings.ApplyLevel();
        settings.Watermark.Enabled.ShouldBeTrue();
        settings.Watermark.Id.ShouldBe("keep-me");
    }

    [Fact]
    public void ApplyLevel_DoesNotResetDecoyAttributes()
    {
        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { AddDecoyAttributes = false } },
            Level = ObfuscationLevel.Aggressive
        };
        settings.ApplyLevel();
        settings.Protection.AntiDecompiler.AddDecoyAttributes.ShouldBeFalse();
        settings.Protection.AntiDecompiler.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void Clone_CopiesEveryPropertyViaReflectionAndJson_AndIsolatesNestedMutations()
    {
        var original = new ObfySettings();
        PopulateNonDefaultValues(original, seed: 1);

        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var originalJson = JsonSerializer.Serialize(original, jsonOptions);

        var clone = original.Clone();
        var cloneJson = JsonSerializer.Serialize(clone, jsonOptions);
        cloneJson.ShouldBe(originalJson);

        AssertAllNestedReferencesAreDistinct(original, clone);

        // Mutate every scalar property and List<string> on the clone; original must stay untouched.
        PopulateNonDefaultValues(clone, seed: 2);
        JsonSerializer.Serialize(original, jsonOptions).ShouldBe(originalJson);
        JsonSerializer.Serialize(clone, jsonOptions).ShouldNotBe(originalJson);
    }

    private static void PopulateNonDefaultValues(object instance, int seed)
    {
        var type = instance.GetType();
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetIndexParameters().Length > 0)
                continue;

            var propType = prop.PropertyType;
            if (propType == typeof(List<string>))
            {
                var list = (List<string>)prop.GetValue(instance)!;
                list.Clear();
                list.Add($"item-{type.Name}-{prop.Name}-{seed}");
                continue;
            }

            if (propType == typeof(List<MemberSelectorRule>))
            {
                var list = (List<MemberSelectorRule>)prop.GetValue(instance)!;
                list.Clear();
                var rule = new MemberSelectorRule();
                PopulateNonDefaultValues(rule, seed);
                list.Add(rule);
                continue;
            }

            if (propType.Namespace == typeof(ObfySettings).Namespace && propType.IsClass)
            {
                var nested = prop.GetValue(instance)!;
                PopulateNonDefaultValues(nested, seed);
                continue;
            }

            if (!prop.CanWrite)
                continue;

            if (propType == typeof(bool))
            {
                var current = (bool)prop.GetValue(instance)!;
                prop.SetValue(instance, seed == 1 ? !current : !(bool)prop.GetValue(instance)!);
            }
            else if (propType == typeof(int))
            {
                prop.SetValue(instance, seed == 1 ? 17 : 23);
            }
            else if (propType == typeof(long))
            {
                prop.SetValue(instance, seed == 1 ? 19L : 29L);
            }
            else if (propType == typeof(string))
            {
                prop.SetValue(instance, prop.Name == nameof(PackingSettings.Rid)
                    ? (seed == 1 ? "portable" : "win-x64")
                    : $"val-{prop.Name}-{seed}");
            }
            else if (propType.IsEnum)
            {
                var values = Enum.GetValues(propType);
                var chosen = values.GetValue((seed == 1 ? values.Length - 1 : 0))!;
                prop.SetValue(instance, chosen);
            }
            else
            {
                throw new NotSupportedException($"Unhandled property type {propType} on {type.Name}.{prop.Name}");
            }
        }
    }

    private static void AssertAllNestedReferencesAreDistinct(object original, object clone)
    {
        clone.ShouldNotBeSameAs(original);
        var type = original.GetType();
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var propType = prop.PropertyType;
            if (propType == typeof(List<string>))
            {
                var origList = prop.GetValue(original);
                var cloneList = prop.GetValue(clone);
                cloneList.ShouldNotBeSameAs(origList, $"{type.Name}.{prop.Name}");
                continue;
            }

            if (propType == typeof(List<MemberSelectorRule>))
            {
                var origList = (List<MemberSelectorRule>)prop.GetValue(original)!;
                var cloneList = (List<MemberSelectorRule>)prop.GetValue(clone)!;
                cloneList.ShouldNotBeSameAs(origList, $"{type.Name}.{prop.Name}");
                cloneList.Count.ShouldBe(origList.Count);
                for (var i = 0; i < origList.Count; i++)
                    AssertAllNestedReferencesAreDistinct(origList[i], cloneList[i]);
                continue;
            }

            if (propType.Namespace == typeof(ObfySettings).Namespace && propType.IsClass)
            {
                var origNested = prop.GetValue(original)!;
                var cloneNested = prop.GetValue(clone)!;
                AssertAllNestedReferencesAreDistinct(origNested, cloneNested);
            }
        }
    }
}
