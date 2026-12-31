using Obfy.App;
using Obfy.App.Sessions;
using Obfy.Common;
using Obfy.Core.Models;
using Shouldly;

namespace Obfy.App.Tests.Sessions;

/// <summary>
/// The WPF <c>SettingsViewModelTests</c> ported to <see cref="ProtectionSession"/> (56 tests), plus the tests for the
/// three logic defects fixed in the lift (UI-039, UI-040, UI-055) and for the patch and snapshot the page uses.
/// </summary>
public class ProtectionSessionTests
{
    private static ObfySettings Settings(ProtectionSession session) => session.ToObfySettings();

    private static Dictionary<string, object?> Patch(params (string Key, object? Value)[] items) =>
        items.ToDictionary(i => i.Key, i => i.Value);

    #region Preset Tests

    [Fact]
    public void ApplyPreset_Minimal_DisablesStringEncryption()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Minimal);
        Settings(session).StringEncryption.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ApplyPreset_Minimal_DisablesControlFlow()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Minimal);
        Settings(session).ControlFlow.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ApplyPreset_Minimal_EnablesSymbolRenaming()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Minimal);
        Settings(session).SymbolRenaming.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Minimal_DisablesAntiDebug()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Minimal);
        Settings(session).Protection.AntiDebug.ShouldBeFalse();
    }

    [Fact]
    public void ApplyPreset_Standard_EnablesStringEncryption()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);
        Settings(session).StringEncryption.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Standard_DisablesControlFlow()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);
        Settings(session).ControlFlow.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesStringEncryption()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).StringEncryption.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesControlFlow()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).ControlFlow.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesAntiDebug()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).Protection.AntiDebug.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesAntiTamper()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).Protection.AntiTamper.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesAntiDecompiler()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).Protection.AntiDecompiler.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesResourceEncryption()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).ResourceEncryption.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesConstantEncryption()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).ConstantEncryption.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplyPreset_Aggressive_SetsHighControlFlowIntensity()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).ControlFlow.Intensity.ShouldBe(80);
    }

    [Fact]
    public void ApplyPreset_Aggressive_EnablesAntiDumpReferenceProxyAndMethodEncryption()
    {
        var session = new ProtectionSession();

        session.ApplyLevel(ObfuscationLevel.Aggressive);

        var settings = Settings(session);
        settings.Protection.AntiDump.ShouldBeTrue();
        settings.Protection.ReferenceProxy.ShouldBeTrue();
        settings.Protection.MethodEncryption.ShouldBeTrue();
        settings.Metadata.RemoveAttributes.ShouldBeTrue();
        settings.ControlFlow.Intensity.ShouldBe(80);
        settings.ConstantEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
    }

    [Fact]
    public void ApplyPreset_Minimal_ClearsAggressiveProtectionsAndResetsIntensity()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);

        session.ApplyLevel(ObfuscationLevel.Minimal);

        var settings = Settings(session);
        settings.Protection.AntiDebug.ShouldBeFalse();
        settings.Protection.AntiTamper.Enabled.ShouldBeFalse();
        settings.Protection.AntiDecompiler.Enabled.ShouldBeFalse();
        settings.Protection.AntiDump.ShouldBeFalse();
        settings.Protection.ReferenceProxy.ShouldBeFalse();
        settings.Protection.MethodEncryption.ShouldBeFalse();
        settings.Metadata.RemoveAttributes.ShouldBeFalse();
        settings.ControlFlow.Intensity.ShouldBe(50);
        settings.ConstantEncryption.Enabled.ShouldBeFalse();
        settings.ResourceEncryption.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void ApplyPreset_Standard_ClearsAggressiveProtectionsAndStripsAttributes()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);

        session.ApplyLevel(ObfuscationLevel.Standard);

        var settings = Settings(session);
        settings.StringEncryption.Enabled.ShouldBeTrue();
        settings.Protection.AntiDebug.ShouldBeFalse();
        settings.Protection.AntiTamper.Enabled.ShouldBeFalse();
        settings.Protection.AntiDecompiler.Enabled.ShouldBeFalse();
        settings.Protection.AntiDump.ShouldBeFalse();
        settings.Protection.ReferenceProxy.ShouldBeFalse();
        settings.Protection.MethodEncryption.ShouldBeFalse();
        settings.Metadata.RemoveAttributes.ShouldBeTrue();
        settings.ControlFlow.Intensity.ShouldBe(50);
    }

    [Fact]
    public void AddExcludedNamespace_AddsTrimmedValue()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("exclusions.namespaces", new[] { "  MyApp.Internal  " });

        Settings(session).Exclusions.Namespaces.ShouldBe(new[] { "MyApp.Internal" });
    }

    [Fact]
    public void AddExcludedNamespace_IgnoresBlankAndDuplicates()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("exclusions.namespaces", new[] { "System", "  ", "System", " System " });

        Settings(session).Exclusions.Namespaces.Count.ShouldBe(1);
    }

    #endregion

    #region Level Change Auto-Apply Tests

    [Fact]
    public void Level_WhenChangedToMinimal_AppliesMinimalPreset()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("stringEncryption.enabled", true);

        session.ApplyLevel(ObfuscationLevel.Minimal);

        Settings(session).StringEncryption.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void Level_WhenChangedToAggressive_AppliesAggressivePreset()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).Protection.AntiDebug.ShouldBeTrue();
    }

    [Fact]
    public void Level_WhenSetToCustom_DoesNotChangeSettings()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("stringEncryption.enabled", false);
        session.UpdateSetting("controlFlow.enabled", true);

        session.ApplyLevel(ObfuscationLevel.Custom);

        var settings = Settings(session);
        settings.StringEncryption.Enabled.ShouldBeFalse();
        settings.ControlFlow.Enabled.ShouldBeTrue();
    }

    #endregion

    #region ToObfySettings Tests

    [Fact]
    public void TogglingFlag_SetsLevelToCustom()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);

        session.UpdateSetting("controlFlow.enabled", true);

        session.Level.ShouldBe(ObfuscationLevel.Custom);
    }

    [Fact]
    public void ChangingAnExclusion_KeepsTheSelectedPreset()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);

        session.Update(Patch(
            ("exclusions.namespaces", new[] { "MyApp.Generated" }),
            ("exclusions.types", new[] { "Secret" }),
            ("exclusions.methods", new[] { "Hidden" })));

        session.Level.ShouldBe(ObfuscationLevel.Standard);
        Settings(session).StringEncryption.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void SelectingCustom_RestoresChoicesFromBeforeThePreset()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("controlFlow.enabled", true);

        session.ApplyLevel(ObfuscationLevel.Minimal);
        Settings(session).ControlFlow.Enabled.ShouldBeFalse();
        Settings(session).StringEncryption.Enabled.ShouldBeFalse();

        session.ApplyLevel(ObfuscationLevel.Standard);
        session.ApplyLevel(ObfuscationLevel.Custom);

        Settings(session).ControlFlow.Enabled.ShouldBeTrue();
        Settings(session).StringEncryption.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ToObfySettings_ConvertsLevel()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        Settings(session).Level.ShouldBe(ObfuscationLevel.Aggressive);
    }

    [Fact]
    public void ToObfySettings_ConvertsStringEncryption()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("stringEncryption.enabled", true),
            ("stringEncryption.algorithm", "Aes256"),
            ("stringEncryption.minStringLength", 5)));

        var settings = Settings(session);

        settings.StringEncryption.Enabled.ShouldBeTrue();
        settings.StringEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Aes256);
        settings.StringEncryption.MinStringLength.ShouldBe(5);
    }

    [Fact]
    public void ToObfySettings_ConvertsControlFlow()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("controlFlow.enabled", true),
            ("controlFlow.mode", "Switch"),
            ("controlFlow.intensity", 75)));

        var settings = Settings(session);

        settings.ControlFlow.Enabled.ShouldBeTrue();
        settings.ControlFlow.Mode.ShouldBe(ControlFlowMode.Switch);
        settings.ControlFlow.Intensity.ShouldBe(75);
    }

    [Fact]
    public void ToObfySettings_ConvertsSymbolRenaming()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("symbolRenaming.enabled", true),
            ("symbolRenaming.mode", "Unreadable"),
            ("symbolRenaming.renameTypes", true),
            ("symbolRenaming.renameMethods", true),
            ("symbolRenaming.renameFields", false),
            ("symbolRenaming.preservePublicApi", true)));

        var settings = Settings(session);

        settings.SymbolRenaming.Enabled.ShouldBeTrue();
        settings.SymbolRenaming.Mode.ShouldBe(NamingMode.Unreadable);
        settings.SymbolRenaming.RenameTypes.ShouldBeTrue();
        settings.SymbolRenaming.RenameMethods.ShouldBeTrue();
        settings.SymbolRenaming.RenameFields.ShouldBeFalse();
        settings.SymbolRenaming.PreservePublicApi.ShouldBeTrue();
    }

    [Fact]
    public void ToObfySettings_ConvertsProtection()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("antiDebug.enabled", true),
            ("antiTamper.enabled", true),
            ("antiDump.enabled", true)));

        var settings = Settings(session);

        settings.Protection.AntiDebug.ShouldBeTrue();
        settings.Protection.AntiTamper.Enabled.ShouldBeTrue();
        settings.Protection.AntiDump.ShouldBeTrue();
    }

    [Fact]
    public void ToObfySettings_ConvertsProxyExternalAndEmbedding()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("referenceProxy.enabled", true),
            ("referenceProxy.proxyExternalCalls", true),
            ("dependencyEmbedding.enabled", true)));

        var settings = Settings(session);

        settings.Protection.ReferenceProxy.ShouldBeTrue();
        settings.Protection.ProxyExternalCalls.ShouldBeTrue();
        settings.DependencyEmbedding.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void FromObfySettings_RoundTripsProxyExternalAndEmbedding()
    {
        var settings = new ObfySettings
        {
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true },
            DependencyEmbedding =
            {
                Enabled = true,
                IncludePatterns = { "Lib.dll" },
                ExcludePatterns = { "Skip.dll" }
            }
        };

        var session = new ProtectionSession();
        session.FromObfySettings(settings);
        var roundTripped = Settings(session);

        roundTripped.Protection.ProxyExternalCalls.ShouldBeTrue();
        roundTripped.DependencyEmbedding.Enabled.ShouldBeTrue();
        roundTripped.DependencyEmbedding.IncludePatterns.ShouldContain("Lib.dll");
        roundTripped.DependencyEmbedding.ExcludePatterns.ShouldContain("Skip.dll");
    }

    [Fact]
    public void FromObfySettings_RoundTripsAssemblyMerge()
    {
        var settings = new ObfySettings { AssemblyMerge = { Enabled = true, Internalize = false } };

        var session = new ProtectionSession();
        session.FromObfySettings(settings);
        var roundTripped = Settings(session);

        roundTripped.AssemblyMerge.Enabled.ShouldBeTrue();
        roundTripped.AssemblyMerge.Internalize.ShouldBeFalse();
    }

    [Fact]
    public void ApplyPreset_Standard_ClearsProxyExternalCalls()
    {
        var session = new ProtectionSession();
        session.Update(Patch(("referenceProxy.enabled", true), ("referenceProxy.proxyExternalCalls", true)));
        session.Level.ShouldBe(ObfuscationLevel.Custom);

        session.ApplyLevel(ObfuscationLevel.Standard);

        var settings = Settings(session);
        settings.Protection.ReferenceProxy.ShouldBeFalse();
        settings.Protection.ProxyExternalCalls.ShouldBeFalse();
    }

    [Fact]
    public void ToObfySettings_ConvertsExclusions()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("exclusions.namespaces", new[] { "System.Security" }),
            ("exclusions.types", new[] { "MyApp.Internal" }),
            ("exclusions.methods", new[] { "Main" })));

        var settings = Settings(session);

        settings.Exclusions.Namespaces.ShouldContain("System.Security");
        settings.Exclusions.Types.ShouldContain("MyApp.Internal");
        settings.Exclusions.Methods.ShouldContain("Main");
    }

    [Fact]
    public void ToObfySettings_ConvertsConstantEncryption()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("constantEncryption.enabled", true),
            ("constantEncryption.algorithm", "Xor"),
            ("constantEncryption.encryptIntegers", true),
            ("constantEncryption.encryptLongs", false)));

        var settings = Settings(session);

        settings.ConstantEncryption.Enabled.ShouldBeTrue();
        settings.ConstantEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
        settings.ConstantEncryption.EncryptIntegers.ShouldBeTrue();
        settings.ConstantEncryption.EncryptLongs.ShouldBeFalse();
    }

    #endregion

    #region FromObfySettings Tests

    [Fact]
    public void FromObfySettings_LoadsLevel()
    {
        var session = new ProtectionSession();
        session.FromObfySettings(ObfySettings.ForLevel(ObfuscationLevel.Aggressive));
        session.Level.ShouldBe(ObfuscationLevel.Aggressive);
    }

    [Fact]
    public void FromObfySettings_LoadsStringEncryption()
    {
        var session = new ProtectionSession();
        var settings = new ObfySettings
        {
            StringEncryption = new StringEncryptionSettings
            {
                Enabled = true,
                Algorithm = EncryptionAlgorithm.Xor,
                MinStringLength = 10
            }
        };

        session.FromObfySettings(settings);

        var loaded = Settings(session);
        loaded.StringEncryption.Enabled.ShouldBeTrue();
        loaded.StringEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
        loaded.StringEncryption.MinStringLength.ShouldBe(10);
    }

    [Fact]
    public void FromObfySettings_LoadsExclusions()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("exclusions.namespaces", new[] { "OldNamespace" }); // Should be cleared
        var settings = new ObfySettings
        {
            Exclusions = new ExclusionRules
            {
                Namespaces = new List<string> { "System", "Microsoft" },
                Types = new List<string> { "MyType" },
                Methods = new List<string> { "DoNotObfuscate" }
            }
        };

        session.FromObfySettings(settings);

        var loaded = Settings(session);
        loaded.Exclusions.Namespaces.Count.ShouldBe(2);
        loaded.Exclusions.Namespaces.ShouldContain("System");
        loaded.Exclusions.Namespaces.ShouldContain("Microsoft");
        loaded.Exclusions.Namespaces.ShouldNotContain("OldNamespace");
        loaded.Exclusions.Types.ShouldContain("MyType");
        loaded.Exclusions.Methods.ShouldContain("DoNotObfuscate");
    }

    [Fact]
    public void FromObfySettings_RoundTrips()
    {
        var original = new ProtectionSession();
        original.ApplyLevel(ObfuscationLevel.Aggressive);
        original.Update(Patch(
            ("stringEncryption.enabled", true),
            ("controlFlow.enabled", true),
            ("controlFlow.intensity", 80),
            ("antiDebug.enabled", true),
            ("exclusions.namespaces", new[] { "Test.Namespace" })));

        var settings = original.ToObfySettings();
        var restored = new ProtectionSession();
        restored.FromObfySettings(settings);
        var after = restored.ToObfySettings();

        restored.Level.ShouldBe(original.Level);
        after.StringEncryption.Enabled.ShouldBe(settings.StringEncryption.Enabled);
        after.ControlFlow.Enabled.ShouldBe(settings.ControlFlow.Enabled);
        after.ControlFlow.Intensity.ShouldBe(settings.ControlFlow.Intensity);
        after.Protection.AntiDebug.ShouldBe(settings.Protection.AntiDebug);
        after.Exclusions.Namespaces.ShouldContain("Test.Namespace");
    }

    [Fact]
    public void ToObfySettings_ConvertsPreserveXamlRuntimeProfileSigningAndInclusions()
    {
        var session = new ProtectionSession();
        session.Update(Patch(
            ("symbolRenaming.preserveXaml", true),
            ("runtimeProfile", "NativeAot"),
            ("signing.enabled", true),
            ("signing.keyFile", "key.snk"),
            ("signing.passwordEnvironmentVariable", "OBFY_PFX"),
            ("inclusions.methods", new[] { "OnlyThis" })));

        var settings = Settings(session);

        settings.SymbolRenaming.PreserveXaml.ShouldBeTrue();
        settings.RuntimeProfile.ShouldBe(RuntimeProfile.NativeAot);
        settings.Signing.Enabled.ShouldBeTrue();
        settings.Signing.KeyFile.ShouldBe("key.snk");
        settings.Signing.PasswordEnvironmentVariable.ShouldBe("OBFY_PFX");
        settings.Inclusions.Methods.ShouldContain("OnlyThis");
    }

    [Fact]
    public void FromObfySettings_RoundTripsRuntimeProfileSigningAndInclusions()
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = RuntimeProfile.UnityIl2Cpp,
            Signing = { Enabled = true, KeyFile = @"C:\keys\lib.snk" },
            Inclusions = { Types = { "OnlyThis" }, Methods = { "Secret*" } },
            SymbolRenaming = { PreserveXaml = true }
        };

        var session = new ProtectionSession();
        session.FromObfySettings(settings);
        var roundTripped = Settings(session);

        roundTripped.RuntimeProfile.ShouldBe(RuntimeProfile.UnityIl2Cpp);
        roundTripped.Signing.Enabled.ShouldBeTrue();
        roundTripped.Signing.KeyFile.ShouldBe(@"C:\keys\lib.snk");
        roundTripped.SymbolRenaming.PreserveXaml.ShouldBeTrue();
        roundTripped.Inclusions.Types.ShouldContain("OnlyThis");
        roundTripped.Inclusions.Methods.ShouldContain("Secret*");
        session.GetSnapshot().RuntimeProfile.ShouldBe("UnityIl2Cpp");
    }

    [Fact]
    public void FromObfySettings_RoundTripsWatermarkAndDecoyAttributes()
    {
        var settings = new ObfySettings
        {
            Watermark = { Enabled = true, Id = "customer-42" },
            Protection = { AntiDecompiler = { AddDecoyAttributes = false } }
        };

        var session = new ProtectionSession();
        session.FromObfySettings(settings);
        var roundTripped = Settings(session);

        roundTripped.Watermark.Enabled.ShouldBeTrue();
        roundTripped.Watermark.Id.ShouldBe("customer-42");
        roundTripped.Protection.AntiDecompiler.AddDecoyAttributes.ShouldBeFalse();
    }

    [Fact]
    public void ToObfySettings_ConvertsPackingEnabled()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("packing.enabled", true);

        var settings = Settings(session);

        settings.Packing.Enabled.ShouldBeTrue();
        settings.Packing.Rid.ShouldBe("win-x64");
    }

    [Fact]
    public void ToObfySettings_ConvertsVirtualizationAndIncremental()
    {
        var session = new ProtectionSession();
        session.Update(Patch(("virtualization.enabled", true), ("incremental.enabled", true)));

        var settings = Settings(session);

        settings.Virtualization.Enabled.ShouldBeTrue();
        settings.Incremental.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void FromObfySettings_RoundTripsPackingEnabled()
    {
        var session = new ProtectionSession();
        session.FromObfySettings(new ObfySettings { Packing = { Enabled = true } });
        Settings(session).Packing.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void FromObfySettings_RoundTripsPackingRidPortable()
    {
        var session = new ProtectionSession();
        session.FromObfySettings(new ObfySettings { Packing = { Enabled = true, Rid = "portable" } });

        var roundTripped = Settings(session);

        roundTripped.Packing.Enabled.ShouldBeTrue();
        roundTripped.Packing.Rid.ShouldBe("portable");
    }

    [Fact]
    public void ApplyPreset_Aggressive_ResetsPackingVirtualizationAndIncremental()
    {
        var session = new ProtectionSession();
        session.Update(Patch(("packing.enabled", true), ("virtualization.enabled", true), ("incremental.enabled", true)));

        session.ApplyLevel(ObfuscationLevel.Aggressive);

        var settings = Settings(session);
        settings.Packing.Enabled.ShouldBeFalse();
        settings.Virtualization.Enabled.ShouldBeFalse();
        settings.Incremental.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void FromObfySettings_RoundTripsFieldsThePanelDoesNotEdit()
    {
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            PostBuildEnabled = true,
            StringEncryption = new StringEncryptionSettings
            {
                EncryptConstantStrings = false,
                EncryptResourceStrings = false,
                MinStringLength = 4
            },
            ConstantEncryption = new ConstantEncryptionSettings { LongThreshold = 40, IntegerThreshold = 7 },
            Virtualization = new VirtualizationSettings { Enabled = true, MaxMethods = 9 },
            ResourceEncryption = new ResourceEncryptionSettings
            {
                Enabled = true,
                IncludePatterns = new List<string> { "App.*" },
                ExcludePatterns = new List<string> { "skip.*" }
            },
            AssemblyMerge = new AssemblyMergeSettings
            {
                Enabled = true,
                Internalize = false,
                ExcludePatterns = new List<string> { "System.*" },
                SearchDirectories = new List<string> { @"C:\libs" },
                PreserveDebugInfo = true
            },
            Exclusions = new ExclusionRules
            {
                Attributes = new List<string> { "MyExcludeAttribute" },
                Namespaces = new List<string> { "Kept.Ns" }
            }
        };

        var session = new ProtectionSession();
        session.FromObfySettings(settings);
        session.UpdateSetting("stringEncryption.minStringLength", 8);
        var roundTripped = Settings(session);

        roundTripped.PostBuildEnabled.ShouldBeTrue();
        roundTripped.StringEncryption.EncryptConstantStrings.ShouldBeFalse();
        roundTripped.StringEncryption.EncryptResourceStrings.ShouldBeFalse();
        roundTripped.StringEncryption.MinStringLength.ShouldBe(8);
        roundTripped.ConstantEncryption.LongThreshold.ShouldBe(40);
        roundTripped.ConstantEncryption.IntegerThreshold.ShouldBe(7);
        roundTripped.Virtualization.Enabled.ShouldBeTrue();
        roundTripped.Virtualization.MaxMethods.ShouldBe(9);
        roundTripped.ResourceEncryption.IncludePatterns.ShouldBe(new[] { "App.*" });
        roundTripped.ResourceEncryption.ExcludePatterns.ShouldBe(new[] { "skip.*" });
        roundTripped.AssemblyMerge.Enabled.ShouldBeTrue();
        roundTripped.AssemblyMerge.Internalize.ShouldBeFalse();
        roundTripped.AssemblyMerge.ExcludePatterns.ShouldBe(new[] { "System.*" });
        roundTripped.AssemblyMerge.SearchDirectories.ShouldBe(new[] { @"C:\libs" });
        roundTripped.AssemblyMerge.PreserveDebugInfo.ShouldBeTrue();
        roundTripped.Exclusions.Attributes.ShouldBe(new[] { "MyExcludeAttribute" });
        roundTripped.Exclusions.Namespaces.ShouldBe(new[] { "Kept.Ns" });
    }

    [Fact]
    public void ApplyPreset_DoesNotResetLoadedPortableRid()
    {
        var session = new ProtectionSession();
        session.FromObfySettings(new ObfySettings { Packing = { Enabled = true, Rid = "portable" } });
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        session.UpdateSetting("packing.enabled", true);

        Settings(session).Packing.Rid.ShouldBe("portable");
    }

    #endregion

    #region Exclusion Collection Tests

    [Fact]
    public void ExcludedNamespaces_CanAddItems()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("exclusions.namespaces", new[] { "System.Security", "System.Reflection" });

        Settings(session).Exclusions.Namespaces.Count.ShouldBe(2);
    }

    [Fact]
    public void ExcludedTypes_CanRemoveItems()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("exclusions.types", new[] { "TypeA", "TypeB" });

        session.UpdateSetting("exclusions.types", new[] { "TypeB" });

        var types = Settings(session).Exclusions.Types;
        types.Count.ShouldBe(1);
        types.ShouldContain("TypeB");
    }

    [Fact]
    public void ExcludedMethods_CanClear()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("exclusions.methods", new[] { "Method1", "Method2" });

        session.UpdateSetting("exclusions.methods", Array.Empty<string>());

        Settings(session).Exclusions.Methods.Count.ShouldBe(0);
    }

    #endregion

    #region Available Options Tests

    [Fact]
    public void AvailableLevels_ContainsAllLevels()
    {
        var levels = new ProtectionSession().GetSnapshot().Choices.Levels;

        levels.ShouldContain("Minimal");
        levels.ShouldContain("Standard");
        levels.ShouldContain("Aggressive");
        levels.ShouldContain("Custom");
    }

    [Fact]
    public void AvailableAlgorithms_ContainsCommonAlgorithms()
    {
        var algorithms = new ProtectionSession().GetSnapshot().Choices.Algorithms;

        algorithms.ShouldContain("Aes256");
        algorithms.ShouldContain("Xor");
    }

    [Fact]
    public void AvailableNamingModes_ContainsAllModes()
    {
        new ProtectionSession().GetSnapshot().Choices.NamingModes.ShouldContain("Unreadable");
    }

    #endregion

    #region Logic defects fixed in the lift

    [Fact]
    public void Level_StaysNonCustom_WhenProfileOrWatermarkChanges()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);

        session.UpdateSetting("runtimeProfile", "NativeAot");
        session.UpdateSetting("watermark.enabled", true);
        session.UpdateSetting("watermark.id", "customer-42");
        session.UpdateSetting("signing.enabled", true);
        session.UpdateSetting("assemblyMerge.enabled", true);
        session.UpdateSetting("dependencyEmbedding.enabled", true);
        session.UpdateSetting("inclusions.types", new[] { "OnlyThis" });
        session.UpdateSetting("exclusions.methods", new[] { "Skip" });

        session.Level.ShouldBe(ObfuscationLevel.Standard);
        session.GetSnapshot().Level.ShouldBe("Standard");
    }

    [Theory]
    [InlineData("virtualization.enabled")]
    [InlineData("packing.enabled")]
    [InlineData("incremental.enabled")]
    public void Level_FlipsToCustom_WhenAnOptionThePresetsTurnOffIsEnabled(string key)
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);

        session.UpdateSetting(key, true);

        session.Level.ShouldBe(ObfuscationLevel.Custom);
    }

    [Fact]
    public void Packing_EnabledAtAPreset_MakesTheLevelCustom_SoTheEnginePacks()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);

        session.UpdateSetting("packing.enabled", true);

        // The engine re-applies a non-Custom level on every run and would turn packing off again.
        var settings = session.ToObfySettings();
        settings.Level.ShouldBe(ObfuscationLevel.Custom);
        settings.Packing.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void Incremental_EnabledAtAPreset_MakesTheLevelCustom_SoTheEngineCaches()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);

        session.UpdateSetting("incremental.enabled", true);

        var settings = session.ToObfySettings();
        settings.Level.ShouldBe(ObfuscationLevel.Custom);
        settings.Incremental.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void CustomRestore_BringsBackPackingAndIncrementalChosenInCustom()
    {
        var session = new ProtectionSession();
        session.Update(Patch(("packing.enabled", true), ("incremental.enabled", true))); // Custom, remembered
        session.ApplyLevel(ObfuscationLevel.Minimal); // a preset turns them off
        Settings(session).Packing.Enabled.ShouldBeFalse();

        session.ApplyLevel(ObfuscationLevel.Custom);

        Settings(session).Packing.Enabled.ShouldBeTrue();
        Settings(session).Incremental.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void CustomRestore_KeepsExclusions()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("controlFlow.enabled", true); // Custom, remembered
        session.ApplyLevel(ObfuscationLevel.Minimal);
        session.Update(Patch(
            ("exclusions.types", new[] { "Keep.Me" }),
            ("inclusions.namespaces", new[] { "OnlyHere" }),
            ("runtimeProfile", "BlazorWasm"),
            ("watermark.enabled", true),
            ("watermark.id", "build-7"),
            ("signing.enabled", true),
            ("signing.keyFile", "my.snk"),
            ("signing.passwordEnvironmentVariable", "OBFY_PFX"),
            ("assemblyMerge.enabled", true),
            ("assemblyMerge.internalize", false),
            ("dependencyEmbedding.enabled", true),
            ("dependencyEmbedding.includePatterns", new[] { "Lib.dll" }),
            ("dependencyEmbedding.excludePatterns", new[] { "Skip.dll" })));
        session.Level.ShouldBe(ObfuscationLevel.Minimal);

        session.ApplyLevel(ObfuscationLevel.Custom);

        var settings = Settings(session);
        settings.ControlFlow.Enabled.ShouldBeTrue(); // the remembered choice is back
        settings.Exclusions.Types.ShouldBe(new[] { "Keep.Me" });
        settings.Inclusions.Namespaces.ShouldBe(new[] { "OnlyHere" });
        settings.RuntimeProfile.ShouldBe(RuntimeProfile.BlazorWasm);
        settings.Watermark.Enabled.ShouldBeTrue();
        settings.Watermark.Id.ShouldBe("build-7");
        settings.Signing.Enabled.ShouldBeTrue();
        settings.Signing.KeyFile.ShouldBe("my.snk");
        settings.Signing.PasswordEnvironmentVariable.ShouldBe("OBFY_PFX");
        settings.AssemblyMerge.Enabled.ShouldBeTrue();
        settings.AssemblyMerge.Internalize.ShouldBeFalse();
        settings.DependencyEmbedding.Enabled.ShouldBeTrue();
        settings.DependencyEmbedding.IncludePatterns.ShouldBe(new[] { "Lib.dll" });
        settings.DependencyEmbedding.ExcludePatterns.ShouldBe(new[] { "Skip.dll" });
    }

    [Theory]
    [InlineData("packing")]
    [InlineData("incremental")]
    [InlineData("virtualization")]
    public void FromObfySettings_PresetConfigWithAnOptionThePresetsTurnOff_BecomesCustom_SoTheRunHonoursIt(string option)
    {
        var settings = new ObfySettings { Level = ObfuscationLevel.Standard };
        switch (option)
        {
            case "packing": settings.Packing.Enabled = true; break;
            case "incremental": settings.Incremental.Enabled = true; break;
            default: settings.Virtualization.Enabled = true; break;
        }

        var session = new ProtectionSession();
        session.FromObfySettings(settings, @"C:\cfg\obfy.json");

        session.Level.ShouldBe(ObfuscationLevel.Custom);
        var run = session.ToObfySettings();
        run.Level.ShouldBe(ObfuscationLevel.Custom);
        run.Packing.Enabled.ShouldBe(option == "packing");
        run.Incremental.Enabled.ShouldBe(option == "incremental");
        run.Virtualization.Enabled.ShouldBe(option == "virtualization");
        session.GetSnapshot().Dirty.ShouldBeFalse();
    }

    [Fact]
    public void FromObfySettings_PresetConfigWithoutThoseOptions_KeepsItsLevel()
    {
        var session = new ProtectionSession();

        session.FromObfySettings(ObfySettings.ForLevel(ObfuscationLevel.Aggressive));

        session.Level.ShouldBe(ObfuscationLevel.Aggressive);
    }

    [Theory]
    [InlineData(ObfuscationLevel.Minimal)]
    [InlineData(ObfuscationLevel.Standard)]
    [InlineData(ObfuscationLevel.Aggressive)]
    public void FromObfySettings_PresetConfigExactlyThePreset_KeepsItsLevel_AndItsOwnIndependentOptions(ObfuscationLevel level)
    {
        // Options no preset governs (watermark, name lists, merge, ...) do not count as a difference.
        var settings = ObfySettings.ForLevel(level);
        settings.Watermark.Enabled = true;
        settings.Watermark.Id = "build-9";
        settings.Exclusions.Types.Add("Keep.Me");
        settings.AssemblyMerge.Enabled = true;
        var session = new ProtectionSession();

        session.FromObfySettings(settings, @"C:\cfg\obfy.json");

        session.Level.ShouldBe(level);
        session.ToObfySettings().Level.ShouldBe(level);
        session.GetSnapshot().Techniques.ShouldAllBe(t => !t.DiffersFromLevel);
    }

    [Theory]
    [InlineData(ObfuscationLevel.Minimal, "controlFlow.enabled")]
    [InlineData(ObfuscationLevel.Standard, "stringEncryption.enabled")]
    [InlineData(ObfuscationLevel.Aggressive, "antiTamper.enabled")]
    [InlineData(ObfuscationLevel.Aggressive, "controlFlow.intensity")]
    [InlineData(ObfuscationLevel.Standard, "metadataRemoval.removeAttributes")]
    [InlineData(ObfuscationLevel.Standard, "constantEncryption.algorithm")]
    public void FromObfySettings_PresetConfigWithSwitchesThatDifferFromThePreset_BecomesCustom_SoTheRunUsesWhatTheScreenShows(
        ObfuscationLevel level, string key)
    {
        // The engine re-applies any non-Custom level on every run, so a file that keeps its level but not its preset's
        // switches would run as the preset. The app loads it as Custom; the command line treats the file the same way.
        var settings = ObfySettings.ForLevel(level);
        Differ(settings, key);
        var session = new ProtectionSession();

        session.FromObfySettings(settings, @"C:\cfg\obfy.json");

        session.Level.ShouldBe(ObfuscationLevel.Custom);
        var run = session.ToObfySettings();
        run.Level.ShouldBe(ObfuscationLevel.Custom); // the engine will not re-apply a preset over it
        session.GetSnapshot().Level.ShouldBe("Custom");
        session.GetSnapshot().Dirty.ShouldBeFalse(); // loading does not make the configuration unsaved
        session.ConfigPath.ShouldBe(@"C:\cfg\obfy.json");

        // What ObfuscationService does with the settings the run hands it: a non-Custom level is re-applied. The result must
        // be the file's switches, not the preset's.
        var engine = session.ToObfySettings();
        if (engine.Level != ObfuscationLevel.Custom)
            engine.ApplyLevel();
        engine.Level = ObfuscationLevel.Custom;
        var presetRun = settings.Clone();
        presetRun.Level = level;
        presetRun.ApplyLevel(); // what the run would have used had the level stayed
        presetRun.Level = ObfuscationLevel.Custom;
        settings.Level = ObfuscationLevel.Custom;
        JsonUtils.Serialize(engine).ShouldBe(JsonUtils.Serialize(settings));
        JsonUtils.Serialize(engine).ShouldNotBe(JsonUtils.Serialize(presetRun));
    }

    [Fact]
    public void FromObfySettings_PresetConfigThatDiffers_LoadedAsCustom_SnapshotAndChangedBadgesFollowTheFilesPreset()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Standard);
        settings.ControlFlow.Enabled = true;
        var session = new ProtectionSession();

        session.FromObfySettings(settings);

        var snapshot = session.GetSnapshot();
        snapshot.Level.ShouldBe("Custom");
        snapshot.Techniques.Single(t => t.Id == "controlFlow").Enabled.ShouldBeTrue();
        snapshot.Techniques.Single(t => t.Id == "controlFlow").DiffersFromLevel.ShouldBeTrue(); // measured against Standard
        snapshot.Techniques.Single(t => t.Id == "stringEncryption").DiffersFromLevel.ShouldBeFalse();
    }

    [Fact]
    public void FromObfySettings_PresetConfigThatDiffers_CustomSnapshotIsTheFilesSwitches()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Standard);
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Intensity = 33;
        var session = new ProtectionSession();
        session.FromObfySettings(settings);

        // Leave Custom for a preset, then come back: the file's switches are what Custom restores.
        session.ApplyLevel(ObfuscationLevel.Minimal);
        Settings(session).ControlFlow.Enabled.ShouldBeFalse();
        session.ApplyLevel(ObfuscationLevel.Custom);

        var restored = Settings(session);
        restored.Level.ShouldBe(ObfuscationLevel.Custom);
        restored.ControlFlow.Enabled.ShouldBeTrue();
        restored.ControlFlow.Intensity.ShouldBe(33);
    }

    [Fact]
    public void FromObfySettings_PresetConfigThatDiffers_DoesNotChangeTheFileOrTheObjectItWasGiven()
    {
        var settings = ObfySettings.ForLevel(ObfuscationLevel.Standard);
        settings.ControlFlow.Enabled = true;
        var session = new ProtectionSession();

        session.FromObfySettings(settings);

        settings.Level.ShouldBe(ObfuscationLevel.Standard); // the caller's object, which holds what the file said
        session.GetSnapshot().Dirty.ShouldBeFalse();
    }

    [Fact]
    public void FromObfySettings_CustomConfig_StaysCustom_AndAPresetConfigThatMatchesAfterCustomStaysAPreset()
    {
        var session = new ProtectionSession();
        session.FromObfySettings(new ObfySettings { Level = ObfuscationLevel.Custom });
        session.Level.ShouldBe(ObfuscationLevel.Custom);

        session.FromObfySettings(ObfySettings.ForLevel(ObfuscationLevel.Minimal));
        session.Level.ShouldBe(ObfuscationLevel.Minimal);
        session.GetSnapshot().Techniques.ShouldAllBe(t => !t.DiffersFromLevel);
    }

    /// <summary>Changes one preset-governed option away from what every preset in the theory gives it.</summary>
    private static void Differ(ObfySettings settings, string key)
    {
        switch (key)
        {
            case "controlFlow.enabled": settings.ControlFlow.Enabled = !settings.ControlFlow.Enabled; break;
            case "controlFlow.intensity": settings.ControlFlow.Intensity = 33; break;
            case "stringEncryption.enabled": settings.StringEncryption.Enabled = !settings.StringEncryption.Enabled; break;
            case "antiTamper.enabled": settings.Protection.AntiTamper.Enabled = !settings.Protection.AntiTamper.Enabled; break;
            case "metadataRemoval.removeAttributes": settings.Metadata.RemoveAttributes = !settings.Metadata.RemoveAttributes; break;
            case "constantEncryption.algorithm": settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Aes256; break;
            default: throw new ArgumentOutOfRangeException(nameof(key), key, null);
        }
    }

    [Fact]
    public void FromObfySettings_PromotedToCustom_RestoresItsChoicesAfterAPreset()
    {
        var session = new ProtectionSession();
        session.FromObfySettings(new ObfySettings { Level = ObfuscationLevel.Standard, Packing = { Enabled = true } });

        session.ApplyLevel(ObfuscationLevel.Minimal);
        Settings(session).Packing.Enabled.ShouldBeFalse();
        session.ApplyLevel(ObfuscationLevel.Custom);

        Settings(session).Packing.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void CustomRestore_KeepsThePackingTargetChosenBeforeEnteringCustom()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("controlFlow.enabled", true); // Custom, remembered with the default rid
        session.ApplyLevel(ObfuscationLevel.Minimal);
        session.UpdateSetting("packing.rid", "portable");
        session.Level.ShouldBe(ObfuscationLevel.Minimal); // the target does not flip the level

        session.ApplyLevel(ObfuscationLevel.Custom);

        Settings(session).Packing.Rid.ShouldBe("portable");
    }

    [Fact]
    public void Watermark_On_EmptyId_ProducesValidationError()
    {
        var session = new ProtectionSession();
        session.GetSnapshot().Errors.ShouldBeEmpty();

        session.UpdateSetting("watermark.enabled", true);

        session.GetSnapshot().Errors.ShouldContain(e => e.Field == "watermark.id");

        session.UpdateSetting("watermark.id", "customer-42");

        session.GetSnapshot().Errors.ShouldBeEmpty();
    }

    #endregion

    #region Patch, event and snapshot behaviour

    [Fact]
    public void Update_UnknownKey_ThrowsAndChangesNothing()
    {
        var session = new ProtectionSession();

        var ex = Should.Throw<ObfyApiException>(() =>
            session.Update(Patch(("controlFlow.enabled", true), ("controlFlow.nonsense", 1))));

        ex.Code.ShouldBe("settings.unknownField");
        Settings(session).ControlFlow.Enabled.ShouldBeFalse();
        session.Level.ShouldBe(ObfuscationLevel.Standard);
    }

    [Fact]
    public void Update_BadValue_ThrowsAndChangesNothing()
    {
        var session = new ProtectionSession();

        var ex = Should.Throw<ObfyApiException>(() =>
            session.Update(Patch(("controlFlow.enabled", true), ("controlFlow.mode", "Sideways"))));

        ex.Code.ShouldBe("settings.invalidValue");
        Settings(session).ControlFlow.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void Update_WholeNumbersAreClampedToTheirRange()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("controlFlow.intensity", 500);
        session.UpdateSetting("stringEncryption.minStringLength", 0);

        Settings(session).ControlFlow.Intensity.ShouldBe(100);
        Settings(session).StringEncryption.MinStringLength.ShouldBe(1);
    }

    [Fact]
    public void Changed_IsRaisedOncePerMutation_AndNotForANoOp()
    {
        var session = new ProtectionSession();
        var raised = 0;
        session.Changed += () => raised++;

        session.Update(Patch(("controlFlow.enabled", true), ("controlFlow.intensity", 70)));
        raised.ShouldBe(1);

        session.UpdateSetting("controlFlow.enabled", true); // already true
        raised.ShouldBe(1);

        session.ApplyLevel(ObfuscationLevel.Minimal);
        raised.ShouldBe(2);
        session.FromObfySettings(new ObfySettings());
        raised.ShouldBe(3);
    }

    [Fact]
    public void ProxyExternalCalls_TurnsTheProxyOn_AndTurningTheProxyOffClearsIt()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("referenceProxy.proxyExternalCalls", true);
        Settings(session).Protection.ReferenceProxy.ShouldBeTrue();

        session.UpdateSetting("referenceProxy.enabled", false);
        Settings(session).Protection.ProxyExternalCalls.ShouldBeFalse();
    }

    [Fact]
    public void LazyMethodEncryption_TurnsMethodEncryptionOn_AndTurningMethodEncryptionOffClearsIt()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("methodEncryption.lazyMethodEncryption", true);
        Settings(session).Protection.MethodEncryption.ShouldBeTrue();
        Settings(session).Protection.LazyMethodEncryption.ShouldBeTrue();

        session.UpdateSetting("methodEncryption.enabled", false);
        Settings(session).Protection.MethodEncryption.ShouldBeFalse();
        Settings(session).Protection.LazyMethodEncryption.ShouldBeFalse();
    }

    [Fact]
    public void JitHookMethodEncryption_TurnsMethodEncryptionOn_AndTurningMethodEncryptionOffClearsIt()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("methodEncryption.jitHookMethodEncryption", true);
        Settings(session).Protection.MethodEncryption.ShouldBeTrue();
        Settings(session).Protection.JitHookMethodEncryption.ShouldBeTrue();

        session.UpdateSetting("methodEncryption.enabled", false);
        Settings(session).Protection.MethodEncryption.ShouldBeFalse();
        Settings(session).Protection.JitHookMethodEncryption.ShouldBeFalse();
    }

    [Fact]
    public void AntiDebugStealth_TurnsAntiDebugOn_AndTurningAntiDebugOffClearsIt()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("antiDebug.antiDebugStealth", true);
        Settings(session).Protection.AntiDebug.ShouldBeTrue();
        Settings(session).Protection.AntiDebugStealth.ShouldBeTrue();

        session.UpdateSetting("antiDebug.enabled", false);
        Settings(session).Protection.AntiDebug.ShouldBeFalse();
        Settings(session).Protection.AntiDebugStealth.ShouldBeFalse();

        session.Update(Patch(("antiDebug.enabled", false), ("antiDebug.antiDebugStealth", true)));
        Settings(session).Protection.AntiDebug.ShouldBeFalse();
        Settings(session).Protection.AntiDebugStealth.ShouldBeFalse();
    }

    [Fact]
    public void Snapshot_ProfileGatesIlProtections_ButKeepsStoredValues()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Aggressive);

        session.UpdateSetting("runtimeProfile", "NativeAot");

        var snapshot = session.GetSnapshot();
        snapshot.Level.ShouldBe("Aggressive");
        foreach (var id in new[] { "methodEncryption", "antiDump", "antiTamper", "dependencyEmbedding" })
        {
            var technique = snapshot.Techniques.Single(t => t.Id == id);
            technique.Available.ShouldBeFalse(id);
            technique.UnavailableReason.ShouldBe("Not available for NativeAOT");
        }

        var virtualization = snapshot.Techniques.Single(t => t.Id == "virtualization");
        virtualization.Available.ShouldBeTrue();
        virtualization.UnavailableReason.ShouldBeNull();

        snapshot.Techniques.Single(t => t.Id == "methodEncryption").Enabled.ShouldBeTrue(); // stored value kept
        snapshot.Techniques.Single(t => t.Id == "antiTamper").Enabled.ShouldBeTrue(); // stored value kept
        var antiDebug = snapshot.Techniques.Single(t => t.Id == "antiDebug");
        antiDebug.Available.ShouldBeTrue();
        antiDebug.UnavailableReason.ShouldBeNull();

        session.UpdateSetting("runtimeProfile", "Default");
        var restored = session.GetSnapshot();
        restored.Techniques.Single(t => t.Id == "antiDump").Available.ShouldBeTrue();
        restored.Techniques.Single(t => t.Id == "antiTamper").Available.ShouldBeTrue();
    }

    [Theory]
    [InlineData("NativeAot", "NativeAOT")]
    [InlineData("UnityIl2Cpp", "Unity IL2CPP")]
    [InlineData("BlazorWasm", "Blazor WebAssembly")]
    public void Snapshot_ProfileGatesNativePacking_ButKeepsItsStoredValue(string profile, string label)
    {
        // RuntimeProfileGating.Apply turns packing off for these runtimes at run time, with a warning: the screen says so first.
        var session = new ProtectionSession();
        session.UpdateSetting("packing.enabled", true);
        session.UpdateSetting("packing.rid", "portable");

        session.UpdateSetting("runtimeProfile", profile);

        var packing = session.GetSnapshot().Techniques.Single(t => t.Id == "packing");
        packing.Available.ShouldBeFalse();
        packing.UnavailableReason.ShouldBe($"Not available for {label}");
        packing.Enabled.ShouldBeTrue(); // the stored value is kept for when the profile changes back
        packing.Options["rid"].ShouldBe("portable");
        Settings(session).Packing.Enabled.ShouldBeTrue();

        session.UpdateSetting("runtimeProfile", "Default");
        var again = session.GetSnapshot().Techniques.Single(t => t.Id == "packing");
        again.Available.ShouldBeTrue();
        again.UnavailableReason.ShouldBeNull();
        again.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void Snapshot_ProfileGates_ExactlyTheTechniquesTheEngineSwitchesOff()
    {
        // The techniques the page greys out for a runtime are the ones RuntimeProfileGating.Apply disables there.
        var session = new ProtectionSession();
        foreach (var profile in new[] { "NativeAot", "UnityIl2Cpp", "BlazorWasm" })
        {
            session.UpdateSetting("runtimeProfile", profile);

            session.GetSnapshot().Techniques.Where(t => !t.Available).Select(t => t.Id).ShouldBe(
                new[] { "dependencyEmbedding", "antiDump", "antiTamper", "methodEncryption", "packing" },
                ignoreOrder: true,
                profile);
        }
    }

    [Fact]
    public void LevelSummary_Minimal_MentionsDebugInformationAsWellAsRenaming()
    {
        // Minimal also removes debug information (ObfySettings.ApplyLevel): it is not "symbol renaming only".
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Minimal);

        var summary = session.GetSnapshot().LevelSummary;

        summary.ShouldContain("debug information");
        summary.ToLowerInvariant().ShouldNotContain("only");
        Settings(session).Metadata.RemoveDebugInfo.ShouldBeTrue();
    }

    [Fact]
    public void Snapshot_OptionsCarryEveryValueOfATechnique()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("constantEncryption.integerThreshold", 9);

        var options = session.GetSnapshot().Techniques.Single(t => t.Id == "constantEncryption").Options;

        options["integerThreshold"].ShouldBe(9);
        options["algorithm"].ShouldBe("Xor");
        options.Keys.ShouldBe(
            new[]
            {
                "algorithm", "encryptIntegers", "encryptLongs", "encryptFloats", "encryptDoubles",
                "integerThreshold", "skipCommonFloats", "skipCommonDoubles", "enableMbaExpressions"
            },
            ignoreOrder: true);

        var cfOptions = session.GetSnapshot().Techniques.Single(t => t.Id == "controlFlow").Options;
        cfOptions.Keys.ShouldBe(["mode", "intensity", "outlineMethods"], ignoreOrder: true);
        cfOptions["outlineMethods"].ShouldBe(false);

        var wmOptions = session.GetSnapshot().Techniques.Single(t => t.Id == "watermark").Options;
        wmOptions.Keys.ShouldBe(["id", "steganographic"], ignoreOrder: true);
        wmOptions["steganographic"].ShouldBe(false);
    }

    [Fact]
    public void Wave3DOptions_OutlineMethodsIsGovernedByLevel_AndSteganographicWatermarkIsLevelIndependent()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("watermark.steganographic", true);
        session.Level.ShouldBe(ObfuscationLevel.Standard);
        session.GetSnapshot().Techniques.Single(t => t.Id == "watermark").DiffersFromLevel.ShouldBeFalse();
        session.GetSnapshot().Techniques.Single(t => t.Id == "watermark").Options["steganographic"].ShouldBe(true);

        session.UpdateSetting("controlFlow.outlineMethods", true);
        session.Level.ShouldBe(ObfuscationLevel.Custom);
        session.GetSnapshot().Techniques.Single(t => t.Id == "controlFlow").DiffersFromLevel.ShouldBeTrue();
        session.GetSnapshot().Techniques.Single(t => t.Id == "controlFlow").Options["outlineMethods"].ShouldBe(true);
    }

    [Fact]
    public void Wave8Options_UnmanagedStringsAndAntiMetadataAnalysis_RoundTripFlipLevelAndRespectCoupling()
    {
        var session = new ProtectionSession();

        // Both default to false in Standard preset.
        var initial = session.GetSnapshot();
        initial.Techniques.Single(t => t.Id == "stringEncryption").Options["unmanagedStrings"].ShouldBe(false);
        initial.Techniques.Single(t => t.Id == "antiDecompiler").Options["antiMetadataAnalysis"].ShouldBe(false);

        // Enabling unmanagedStrings flips preset level to Custom and updates ObfySettings.
        session.UpdateSetting("stringEncryption.unmanagedStrings", true);
        session.Level.ShouldBe(ObfuscationLevel.Custom);
        session.GetSnapshot().Techniques.Single(t => t.Id == "stringEncryption").DiffersFromLevel.ShouldBeTrue();
        session.GetSnapshot().Techniques.Single(t => t.Id == "stringEncryption").Options["unmanagedStrings"].ShouldBe(true);
        session.ToObfySettings().StringEncryption.UnmanagedStrings.ShouldBeTrue();

        // Reset back to Standard, then flip antiMetadataAnalysis independently of antiDecompiler.enabled.
        session.ApplyLevel(ObfuscationLevel.Standard);
        session.GetSnapshot().Techniques.Single(t => t.Id == "antiDecompiler").Options["antiMetadataAnalysis"].ShouldBe(false);

        session.UpdateSetting("antiDecompiler.antiMetadataAnalysis", true);
        session.Level.ShouldBe(ObfuscationLevel.Custom);
        var antiDec = session.GetSnapshot().Techniques.Single(t => t.Id == "antiDecompiler");
        antiDec.DiffersFromLevel.ShouldBeTrue();
        antiDec.Options["antiMetadataAnalysis"].ShouldBe(true);
        antiDec.Enabled.ShouldBe(false);
        session.ToObfySettings().Protection.AntiMetadataAnalysis.ShouldBeTrue();
        session.ToObfySettings().Protection.AntiDecompiler.Enabled.ShouldBeFalse();

        // Switching to NativeAot does not grey out antiDecompiler (runtime gating handles antiMetadataAnalysis cleanly).
        session.UpdateSetting("runtimeProfile", "NativeAot");
        var nativeAntiDec = session.GetSnapshot().Techniques.Single(t => t.Id == "antiDecompiler");
        nativeAntiDec.Available.ShouldBeTrue();
        nativeAntiDec.UnavailableReason.ShouldBeNull();
    }

    [Fact]
    public void Wave12COption_NativeOffload_RoundTripsFlipsLevelAndStaysIndependentOfVirtualization()
    {
        var session = new ProtectionSession();
        session.GetSnapshot().Techniques.Single(t => t.Id == "virtualization").Options["nativeOffload"].ShouldBe(false);

        session.UpdateSetting("virtualization.nativeOffload", true);
        session.Level.ShouldBe(ObfuscationLevel.Custom);
        var vm = session.GetSnapshot().Techniques.Single(t => t.Id == "virtualization");
        vm.DiffersFromLevel.ShouldBeTrue();
        vm.Options["nativeOffload"].ShouldBe(true);
        vm.Enabled.ShouldBe(false);
        session.ToObfySettings().Protection.NativeOffload.ShouldBeTrue();
        session.ToObfySettings().Virtualization.Enabled.ShouldBeFalse();

        session.UpdateSetting("runtimeProfile", "NativeAot");
        var nativeVm = session.GetSnapshot().Techniques.Single(t => t.Id == "virtualization");
        nativeVm.Available.ShouldBeTrue();
        nativeVm.UnavailableReason.ShouldBeNull();
    }

    [Fact]
    public void Snapshot_DiffersFromLevel_MarksTechniquesChangedFromThePreset()
    {
        var session = new ProtectionSession();
        session.GetSnapshot().Techniques.ShouldAllBe(t => !t.DiffersFromLevel);

        session.UpdateSetting("controlFlow.enabled", true);

        var snapshot = session.GetSnapshot();
        snapshot.Level.ShouldBe("Custom");
        snapshot.Techniques.Single(t => t.Id == "controlFlow").DiffersFromLevel.ShouldBeTrue();
        snapshot.Techniques.Single(t => t.Id == "stringEncryption").DiffersFromLevel.ShouldBeFalse();

        session.ApplyLevel(ObfuscationLevel.Standard);
        session.GetSnapshot().Techniques.ShouldAllBe(t => !t.DiffersFromLevel);
    }

    [Fact]
    public void Snapshot_TracksConfigPathAndDirtyFlag()
    {
        var session = new ProtectionSession();
        var fresh = session.GetSnapshot();
        fresh.ConfigPath.ShouldBeNull();
        fresh.Dirty.ShouldBeFalse();

        session.FromObfySettings(new ObfySettings(), @"C:\cfg\obfy.json");
        session.GetSnapshot().ConfigPath.ShouldBe(@"C:\cfg\obfy.json");
        session.GetSnapshot().Dirty.ShouldBeFalse();

        session.UpdateSetting("exclusions.types", new[] { "X" });
        session.GetSnapshot().Dirty.ShouldBeTrue();

        session.MarkSaved(@"C:\cfg\other.json");
        session.GetSnapshot().ConfigPath.ShouldBe(@"C:\cfg\other.json");
        session.GetSnapshot().Dirty.ShouldBeFalse();
    }

    [Fact]
    public void Snapshot_SigningErrors_NameTheFieldAtFault()
    {
        var session = new ProtectionSession();

        session.UpdateSetting("signing.enabled", true);
        session.GetSnapshot().Errors.Select(e => e.Field).ShouldBe(new[] { "signing.keyFile" });

        session.UpdateSetting("signing.keyFile", @"C:\no\such\key.pfx");
        session.GetSnapshot().Errors.Select(e => e.Field)
            .ShouldBe(new[] { "signing.keyFile", "signing.passwordEnvironmentVariable" });

        session.UpdateSetting("signing.enabled", false);
        session.GetSnapshot().Errors.ShouldBeEmpty();
    }

    [Fact]
    public void Snapshot_SerializesWithCamelCaseNamesAndStringEnums()
    {
        var session = new ProtectionSession();
        session.UpdateSetting("runtimeProfile", "UnityIl2Cpp");

        var json = JsonUtils.Serialize(session.GetSnapshot());

        json.ShouldContain("\"level\":\"Standard\"");
        json.ShouldContain("\"runtimeProfile\":\"UnityIl2Cpp\"");
        json.ShouldContain("\"id\":\"stringEncryption\"");
        json.ShouldContain("\"unavailableReason\":\"Not available for Unity IL2CPP\"");
        json.ShouldContain("\"minStringLength\":3");
        json.ShouldContain("\"differsFromLevel\":false");
    }

    #endregion

    #region Events and revision

    private sealed class RecordingPublisher : Obfy.App.Services.IEventPublisher
    {
        public List<(string Name, object? Data)> Published { get; } = [];
        public void Publish(string eventName, object? data) => Published.Add((eventName, data));
    }

    [Fact]
    public void EveryChange_PublishesSettingsChangedWithTheNewSnapshot()
    {
        var events = new RecordingPublisher();
        var session = new ProtectionSession(events);

        session.UpdateSetting("controlFlow.enabled", true);
        session.UpdateSetting("controlFlow.enabled", true); // no-op
        session.ApplyLevel(ObfuscationLevel.Minimal);
        session.FromObfySettings(new ObfySettings(), @"C:\cfg.json");
        session.MarkSaved(@"C:\cfg.json");

        events.Published.Select(p => p.Name).ShouldAllBe(n => n == AppEvents.SettingsChanged);
        events.Published.Count.ShouldBe(4);
        var first = events.Published[0].Data.ShouldBeOfType<Obfy.App.Models.SettingsSnapshot>();
        first.Level.ShouldBe("Custom");
        first.Dirty.ShouldBeTrue();
    }

    [Fact]
    public void Revision_RisesWithEveryChange_AndNotForANoOp()
    {
        var session = new ProtectionSession();
        var r0 = session.GetSnapshot().Revision;

        session.UpdateSetting("controlFlow.enabled", true);
        var r1 = session.GetSnapshot().Revision;
        session.UpdateSetting("controlFlow.enabled", true);
        var r2 = session.GetSnapshot().Revision;
        session.ApplyLevel(ObfuscationLevel.Aggressive);
        var r3 = session.GetSnapshot().Revision;

        r1.ShouldBeGreaterThan(r0);
        r2.ShouldBe(r1);
        r3.ShouldBeGreaterThan(r2);
    }

    [Fact]
    public void MarkSaved_WithExpectedRevision_ClearsDirtyOnlyWhenRevisionMatches()
    {
        var session = new ProtectionSession();
        session.FromObfySettings(new ObfySettings(), @"C:\first.json");
        session.UpdateSetting("controlFlow.enabled", true);
        var capturedRevision = session.CaptureSettings().Revision;

        // Settings change concurrently before the write completes.
        session.UpdateSetting("stringEncryption.enabled", false);

        session.MarkSaved(@"C:\second.json", capturedRevision);

        var snapshot = session.GetSnapshot();
        snapshot.Dirty.ShouldBeTrue();
        snapshot.ConfigPath.ShouldBe(@"C:\first.json");

        // Now save at the latest revision.
        var currentRevision = session.CaptureSettings().Revision;
        session.MarkSaved(@"C:\second.json", currentRevision);

        var updated = session.GetSnapshot();
        updated.Dirty.ShouldBeFalse();
        updated.ConfigPath.ShouldBe(@"C:\second.json");
    }

    [Fact]
    public void DefaultConstructor_BoundsSigningKeyProbingThroughPathProbe()
    {
        var session = new ProtectionSession(new RecordingPublisher());
        session.UpdateSetting("signing.enabled", true);
        session.UpdateSetting("signing.keyFile", @"Z:\missing\key.snk");

        var errors = session.ValidationErrors();

        errors.ShouldContain(e => e.Field == "signing.keyFile");
    }

    [Fact]
    public async Task StalePublish_SkipsEventPublish_ButStillInvokesChanged()
    {
        var events = new RecordingPublisher();
        using var firstSnapshotEntered = new ManualResetEventSlim();
        using var releaseFirstSnapshot = new ManualResetEventSlim();
        var pauseNextProbe = 0;

        var session = new ProtectionSession(events, fileExists: path =>
        {
            if (path == @"C:\slow\key.snk" && Interlocked.Exchange(ref pauseNextProbe, 0) == 1)
            {
                firstSnapshotEntered.Set();
                releaseFirstSnapshot.Wait(TimeSpan.FromSeconds(15)).ShouldBeTrue();
            }

            return false;
        });

        var changedCount = 0;
        session.Changed += () => Interlocked.Increment(ref changedCount);

        session.UpdateSetting("signing.enabled", true);
        events.Published.Clear();
        Interlocked.Exchange(ref changedCount, 0);

        Volatile.Write(ref pauseNextProbe, 1);
        // Use a dedicated LongRunning thread so thread-pool starvation under parallel CI test load cannot delay entry.
        var first = Task.Factory.StartNew(
            () => session.UpdateSetting("signing.keyFile", @"C:\slow\key.snk"),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        firstSnapshotEntered.Wait(TimeSpan.FromSeconds(15)).ShouldBeTrue();

        // Second mutation completes and publishes the newer revision before the first enters _publishGate.
        session.UpdateSetting("signing.keyFile", @"C:\fast\key.snk");

        releaseFirstSnapshot.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(15));

        events.Published.Count.ShouldBe(1);
        var published = events.Published[0].Data.ShouldBeOfType<Obfy.App.Models.SettingsSnapshot>();
        published.Revision.ShouldBe(session.Revision);
        Volatile.Read(ref changedCount).ShouldBe(2);
    }

    [Fact]
    public void SymbolRenaming_RewriteXaml_UpdatesMarksCustomAndRoundTrips()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);
        session.ToObfySettings().SymbolRenaming.RewriteXaml.ShouldBeFalse();

        session.UpdateSetting("symbolRenaming.rewriteXaml", true);

        session.Level.ShouldBe(ObfuscationLevel.Custom);
        session.ToObfySettings().SymbolRenaming.RewriteXaml.ShouldBeTrue();

        var restored = new ProtectionSession();
        restored.FromObfySettings(session.ToObfySettings());
        restored.ToObfySettings().SymbolRenaming.RewriteXaml.ShouldBeTrue();

        restored.ApplyLevel(ObfuscationLevel.Aggressive);
        restored.ToObfySettings().SymbolRenaming.RewriteXaml.ShouldBeFalse();
    }

    [Fact]
    public void Packing_SelfContainedAndRuntimeRoot_CouplesWithPackingEnabled_MarksCustom_AndResetsOnPreset()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);
        session.ToObfySettings().Packing.SelfContained.ShouldBeFalse();
        session.ToObfySettings().Packing.RuntimeRoot.ShouldBeNull();

        session.UpdateSetting("packing.selfContained", true);

        session.Level.ShouldBe(ObfuscationLevel.Custom);
        session.ToObfySettings().Packing.Enabled.ShouldBeTrue();
        session.ToObfySettings().Packing.SelfContained.ShouldBeTrue();

        session.UpdateSetting("packing.runtimeRoot", "  C:\\runtime  ");
        session.ToObfySettings().Packing.RuntimeRoot.ShouldBe(@"C:\runtime");

        var restored = new ProtectionSession();
        restored.FromObfySettings(session.ToObfySettings());
        restored.ToObfySettings().Packing.SelfContained.ShouldBeTrue();
        restored.ToObfySettings().Packing.RuntimeRoot.ShouldBe(@"C:\runtime");

        restored.UpdateSetting("packing.enabled", false);
        restored.ToObfySettings().Packing.Enabled.ShouldBeFalse();
        restored.ToObfySettings().Packing.SelfContained.ShouldBeFalse();

        restored.UpdateSetting("packing.runtimeRoot", "   ");
        restored.ToObfySettings().Packing.RuntimeRoot.ShouldBeNull();

        session.ApplyLevel(ObfuscationLevel.Aggressive);
        session.ToObfySettings().Packing.Enabled.ShouldBeFalse();
        session.ToObfySettings().Packing.SelfContained.ShouldBeFalse();
        session.ToObfySettings().Packing.RuntimeRoot.ShouldBeNull();
    }

    [Fact]
    public void V23Options_MultiVmNativeVmMobileRaspPolymorphicAndReproducible_RoundTripAndCoupleCleanly()
    {
        var session = new ProtectionSession();
        session.ApplyLevel(ObfuscationLevel.Standard);

        // Level-independent v2.3 options keep Standard level intact.
        session.UpdateSetting("symbolRenaming.preserveInternalsVisibleTo", false);
        session.UpdateSetting("reproducible.seed", "  release-2.3  ");
        session.Level.ShouldBe(ObfuscationLevel.Standard);
        session.ToObfySettings().Reproducible.ShouldBeTrue();
        session.ToObfySettings().Seed.ShouldBe("release-2.3");
        session.ToObfySettings().SymbolRenaming.PreserveInternalsVisibleTo.ShouldBeFalse();

        // Governed v2.3 options flip to Custom and honor coupling rules.
        session.Update(Patch(
            ("virtualization.vmInstances", 4),
            ("virtualization.nativeVm", true),
            ("antiDecompiler.polymorphicConfusion", false),
            ("antiDebug.enableMobileRasp", true),
            ("packing.polymorphicKeySchedule", true)));

        session.Level.ShouldBe(ObfuscationLevel.Custom);
        var settings = session.ToObfySettings();
        settings.Virtualization.Enabled.ShouldBeTrue();
        settings.Virtualization.VmInstances.ShouldBe(4);
        settings.Virtualization.NativeVm.ShouldBeTrue();
        settings.Protection.AntiDecompiler.PolymorphicConfusion.ShouldBeFalse();
        settings.Protection.AntiDebug.ShouldBeTrue();
        settings.Protection.Rasp.EnableMobileRasp.ShouldBeTrue();
        settings.Packing.Enabled.ShouldBeTrue();
        settings.Packing.PolymorphicKeySchedule.ShouldBeTrue();

        // Disabling parent switches clears coupled child switches.
        session.Update(Patch(
            ("virtualization.enabled", false),
            ("antiDebug.enabled", false),
            ("packing.enabled", false)));

        var cleared = session.ToObfySettings();
        cleared.Virtualization.NativeVm.ShouldBeFalse();
        cleared.Protection.Rasp.EnableMobileRasp.ShouldBeFalse();
        cleared.Packing.PolymorphicKeySchedule.ShouldBeFalse();

        // Reproducible and IVT settings survive switching presets and restoring Custom.
        session.ApplyLevel(ObfuscationLevel.Minimal);
        session.ApplyLevel(ObfuscationLevel.Custom);
        session.ToObfySettings().Reproducible.ShouldBeTrue();
        session.ToObfySettings().Seed.ShouldBe("release-2.3");
        session.ToObfySettings().SymbolRenaming.PreserveInternalsVisibleTo.ShouldBeFalse();
    }

    #endregion
}
