using System.Text.Json;
using Obfy.Console.Wizard;
using Obfy.Core.Models;
using Shouldly;

namespace Obfy.Console.Tests;

public class WizardDefaultsTests
{
    [Fact]
    public void ApplyUseCaseDefaults_Unity_SetsIl2CppProfile()
    {
        var context = new WizardContext
        {
            UseCase = "Game (Unity)",
            Settings = new ObfySettings()
        };

        ConfigurationWizard.ApplyUseCaseDefaults(context);

        context.Settings.RuntimeProfile.ShouldBe(RuntimeProfile.UnityIl2Cpp);
        context.Settings.Exclusions.Namespaces.ShouldContain("UnityEngine");
        context.Settings.Exclusions.Namespaces.ShouldContain("UnityEngine.*");
        context.Settings.Exclusions.Namespaces.ShouldContain("Unity");
        context.Settings.Exclusions.Namespaces.ShouldContain("Unity.*");
    }

    [Fact]
    public void ApplyUseCaseDefaults_Desktop_SetsPreserveXaml()
    {
        var context = new WizardContext
        {
            UseCase = "Desktop Application",
            Settings = new ObfySettings()
        };

        ConfigurationWizard.ApplyUseCaseDefaults(context);

        context.Settings.SymbolRenaming.PreserveXaml.ShouldBeTrue();
    }

    [Fact]
    public void ApplyUseCaseDefaults_Blazor_SetsBlazorWasmProfile()
    {
        var context = new WizardContext
        {
            UseCase = "Blazor WebAssembly",
            Settings = new ObfySettings()
        };

        ConfigurationWizard.ApplyUseCaseDefaults(context);

        context.Settings.RuntimeProfile.ShouldBe(RuntimeProfile.BlazorWasm);
    }

    [Fact]
    public void ApplyUseCaseDefaults_Maui_SetsPreserveXaml()
    {
        var context = new WizardContext
        {
            UseCase = "MAUI / Mobile",
            Settings = new ObfySettings()
        };

        ConfigurationWizard.ApplyUseCaseDefaults(context);

        context.Settings.SymbolRenaming.PreserveXaml.ShouldBeTrue();
    }

    [Fact]
    public void ApplyUseCaseDefaults_ClassLibrary_PreservesPublicApi()
    {
        var context = new WizardContext
        {
            UseCase = "Class Library / NuGet Package",
            Settings = new ObfySettings()
        };

        ConfigurationWizard.ApplyUseCaseDefaults(context);

        context.Settings.SymbolRenaming.PreservePublicApi.ShouldBeTrue();
    }

    [Fact]
    public void ApplyUseCaseDefaults_AspNet_ExcludesMvcAttributes()
    {
        var context = new WizardContext
        {
            UseCase = "Web Application (ASP.NET)",
            Settings = new ObfySettings()
        };

        ConfigurationWizard.ApplyUseCaseDefaults(context);

        context.Settings.Exclusions.Attributes.ShouldContain("Microsoft.AspNetCore.Mvc.RouteAttribute");
        context.Settings.Exclusions.Attributes.ShouldContain("Microsoft.AspNetCore.Mvc.ApiControllerAttribute");
    }

    [Fact]
    public void ApplyUseCaseDefaults_IsPublicApi_PreservesPublicNames()
    {
        var context = new WizardContext
        {
            UseCase = "Desktop Application",
            IsPublicApi = true,
            Settings = new ObfySettings()
        };

        ConfigurationWizard.ApplyUseCaseDefaults(context);

        context.Settings.SymbolRenaming.PreservePublicApi.ShouldBeTrue();
        context.Settings.SymbolRenaming.PreserveXaml.ShouldBeTrue();
    }

    [Fact]
    public async Task GenerateConfigAsync_WritesUseCaseDefaultsToNewFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "obfy-wiz-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "obfy.json");
        try
        {
            var context = new WizardContext
            {
                UseCase = "Game (Unity)",
                Settings = new ObfySettings(),
                OutputFile = new FileInfo(path)
            };

            var ok = await ConfigurationWizard.GenerateConfigAsync(context);

            ok.ShouldBeTrue();
            File.Exists(path).ShouldBeTrue();
            var settings = JsonSerializer.Deserialize<ObfySettings>(
                await File.ReadAllTextAsync(path),
                new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    // The wizard writes enums as names, like `config generate` (the schema rejects numbers).
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                });
            settings.ShouldNotBeNull();
            settings!.RuntimeProfile.ShouldBe(RuntimeProfile.UnityIl2Cpp);
            settings.Exclusions.Namespaces.ShouldContain("UnityEngine");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task RunStepsAsync_AdvancedTechniqueCustomization_MarksLevelCustom()
    {
        var wizard = new ConfigurationWizard();
        var context = new WizardContext { IsQuickMode = false };

        var exitCode = await wizard.RunStepsAsync(context, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.ControlFlow.Enabled = true)
        ]);

        exitCode.ShouldBe(0);
        context.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        context.Settings.ControlFlow.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task RunStepsAsync_AdvancedOptionDeltaOnly_MarksLevelCustom()
    {
        var wizard = new ConfigurationWizard();
        var context = new WizardContext { IsQuickMode = false };

        var exitCode = await wizard.RunStepsAsync(context, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.StringEncryption.Algorithm = EncryptionAlgorithm.Xor)
        ]);

        exitCode.ShouldBe(0);
        context.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        context.Settings.StringEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
    }

    [Fact]
    public async Task RunStepsAsync_CacheStringsOrAntiDebugStealthDeltaOnly_MarksLevelCustom()
    {
        var wizard = new ConfigurationWizard();

        var cacheContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(cacheContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.StringEncryption.CacheStrings = false)
        ])).ShouldBe(0);
        cacheContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        cacheContext.Settings.StringEncryption.CacheStrings.ShouldBeFalse();

        var stealthContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(stealthContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.Protection.AntiDebugStealth = true)
        ])).ShouldBe(0);
        stealthContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        stealthContext.Settings.Protection.AntiDebugStealth.ShouldBeTrue();
    }

    [Fact]
    public async Task RunStepsAsync_UnmanagedStringsOrAntiMetadataDeltaOnly_MarksLevelCustom()
    {
        var wizard = new ConfigurationWizard();

        var unmanagedContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(unmanagedContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.StringEncryption.UnmanagedStrings = true)
        ])).ShouldBe(0);
        unmanagedContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        unmanagedContext.Settings.StringEncryption.UnmanagedStrings.ShouldBeTrue();

        var antiMetadataContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(antiMetadataContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.Protection.AntiMetadataAnalysis = true)
        ])).ShouldBe(0);
        antiMetadataContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        antiMetadataContext.Settings.Protection.AntiMetadataAnalysis.ShouldBeTrue();

        var rewriteXamlContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(rewriteXamlContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.SymbolRenaming.RewriteXaml = true)
        ])).ShouldBe(0);
        rewriteXamlContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        rewriteXamlContext.Settings.SymbolRenaming.RewriteXaml.ShouldBeTrue();

        var jitHookContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(jitHookContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.Protection.JitHookMethodEncryption = true)
        ])).ShouldBe(0);
        jitHookContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        jitHookContext.Settings.Protection.JitHookMethodEncryption.ShouldBeTrue();

        var nativeOffloadContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(nativeOffloadContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.Protection.NativeOffload = true)
        ])).ShouldBe(0);
        nativeOffloadContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        nativeOffloadContext.Settings.Protection.NativeOffload.ShouldBeTrue();

        var selfContainedContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(selfContainedContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.Packing.SelfContained = true)
        ])).ShouldBe(0);
        selfContainedContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        selfContainedContext.Settings.Packing.SelfContained.ShouldBeTrue();

        var runtimeRootContext = new WizardContext { IsQuickMode = false };
        (await wizard.RunStepsAsync(runtimeRootContext, [
            new FakeProtectionLevelStep(ObfuscationLevel.Standard),
            new FakeTechniqueEditStep(s => s.Packing.RuntimeRoot = @"C:\custom-runtime")
        ])).ShouldBe(0);
        runtimeRootContext.Settings.Level.ShouldBe(ObfuscationLevel.Custom);
        runtimeRootContext.Settings.Packing.RuntimeRoot.ShouldBe(@"C:\custom-runtime");
    }

    [Fact]
    public async Task RunStepsAsync_AdvancedUnmodifiedPreset_KeepsPresetLevel()
    {
        var wizard = new ConfigurationWizard();
        var context = new WizardContext { IsQuickMode = false };

        var exitCode = await wizard.RunStepsAsync(context, [
            new FakeProtectionLevelStep(ObfuscationLevel.Aggressive),
            new FakeTechniqueEditStep(_ => { })
        ]);

        exitCode.ShouldBe(0);
        context.Settings.Level.ShouldBe(ObfuscationLevel.Aggressive);
    }

    [Fact]
    public async Task GenerateConfigAsync_WithContradictoryPresetLevel_WritesLevelCustom()
    {
        var dir = Path.Combine(Path.GetTempPath(), "obfy-wiz-custom-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "obfy.json");
        try
        {
            var settings = ObfySettings.ForLevel(ObfuscationLevel.Standard);
            settings.ControlFlow.Enabled = true;
            var context = new WizardContext
            {
                UseCase = "Console Application",
                Settings = settings,
                OutputFile = new FileInfo(path)
            };

            using var capture = new AnsiConsoleCapture();
            (await ConfigurationWizard.GenerateConfigAsync(context)).ShouldBeTrue();

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            document.RootElement.GetProperty("level").GetString().ShouldBe("Custom");
            document.RootElement.GetProperty("controlFlow").GetProperty("enabled").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class FakeProtectionLevelStep(ObfuscationLevel level) : Obfy.Console.Wizard.Steps.ProtectionLevelStep
    {
        public override Task ExecuteAsync(WizardContext context)
        {
            context.Settings = ObfySettings.ForLevel(level);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTechniqueEditStep(Action<ObfySettings> mutate) : WizardStep
    {
        public override string Title => "Fake Edit";

        public override Task ExecuteAsync(WizardContext context)
        {
            mutate(context.Settings);
            return Task.CompletedTask;
        }
    }
}
