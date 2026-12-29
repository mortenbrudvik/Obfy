using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public class RuntimeProfileGatingTests
{
    [Theory]
    [InlineData(RuntimeProfile.NativeAot, "NativeAOT")]
    [InlineData(RuntimeProfile.UnityIl2Cpp, "Unity IL2CPP")]
    [InlineData(RuntimeProfile.BlazorWasm, "Blazor WebAssembly")]
    public void Apply_DisablesEmbeddingOnRestrictedProfiles(RuntimeProfile profile, string label)
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            DependencyEmbedding = { Enabled = true },
            Packing = { Enabled = true },
            Protection = { MethodEncryption = true, AntiDump = true, AntiTamper = { Enabled = true } }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        settings.DependencyEmbedding.Enabled.ShouldBeFalse();
        settings.Packing.Enabled.ShouldBeFalse();
        settings.Protection.MethodEncryption.ShouldBeFalse();
        settings.Protection.AntiDump.ShouldBeFalse();
        settings.Protection.AntiTamper.Enabled.ShouldBeFalse();
        context.Warnings.ShouldContain(w => w.Contains("Dependency embedding disabled", StringComparison.OrdinalIgnoreCase)
                                           && w.Contains(label));
        context.Warnings.ShouldContain(w => w.Contains("Native packing disabled", StringComparison.OrdinalIgnoreCase)
                                           && w.Contains(label));
        context.Warnings.ShouldContain(w => w.Contains("Anti-tamper disabled", StringComparison.OrdinalIgnoreCase)
                                           && w.Contains(label));
        RuntimeProfileGating.BlocksAssemblyResolve(profile).ShouldBeTrue();
        RuntimeProfileGating.BlocksPeProtections(profile).ShouldBeTrue();
        RuntimeProfileGating.AllowsPeMutation(profile).ShouldBeFalse();
        RuntimeProfileGating.AllowsAntiTamper(profile).ShouldBeFalse();
        RuntimeProfileGating.AllowsKernel32PInvoke(profile).ShouldBeFalse();
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public void Apply_RestrictedProfiles_KeepAntiDebugEnabled(RuntimeProfile profile)
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            Protection = { AntiDebug = true, AntiDump = true, MethodEncryption = true }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        settings.Protection.AntiDebug.ShouldBeTrue();
        settings.Protection.AntiDump.ShouldBeFalse();
        settings.Protection.MethodEncryption.ShouldBeFalse();
        RuntimeProfileGating.AllowsKernel32PInvoke(profile).ShouldBeFalse();
        RuntimeProfileGating.AllowsPeMutation(profile).ShouldBeFalse();
    }

    [Fact]
    public void Apply_DefaultProfileKeepsEmbeddingAndPeProtections()
    {
        var settings = new ObfySettings
        {
            DependencyEmbedding = { Enabled = true },
            Packing = { Enabled = true },
            Protection = { MethodEncryption = true, AntiDump = true, AntiTamper = { Enabled = true } }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        settings.DependencyEmbedding.Enabled.ShouldBeTrue();
        settings.Packing.Enabled.ShouldBeTrue();
        settings.Protection.MethodEncryption.ShouldBeTrue();
        settings.Protection.AntiDump.ShouldBeTrue();
        settings.Protection.AntiTamper.Enabled.ShouldBeTrue();
        RuntimeProfileGating.AllowsPeMutation(RuntimeProfile.Default).ShouldBeTrue();
        RuntimeProfileGating.AllowsAntiTamper(RuntimeProfile.Default).ShouldBeTrue();
        RuntimeProfileGating.AllowsKernel32PInvoke(RuntimeProfile.Default).ShouldBeTrue();
        context.Warnings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public void Apply_KeepsVirtualizationEnabledOnRestrictedProfiles(RuntimeProfile profile)
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            StringEncryption = { Enabled = false },
            Virtualization = { Enabled = true }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);
        RuntimeProfileGating.Apply(settings, context);
        settings.Virtualization.Enabled.ShouldBeTrue();
        context.Warnings.ShouldBeEmpty();
        RuntimeProfileGating.AllowsManagedVm(profile).ShouldBeTrue();
    }

    [Fact]
    public void Apply_DowngradesAes256ToXorOnBlazorWasm()
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = RuntimeProfile.BlazorWasm,
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256 },
            ConstantEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256 },
            ResourceEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256 }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        settings.StringEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
        settings.ConstantEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
        settings.ResourceEncryption.Algorithm.ShouldBe(EncryptionAlgorithm.Xor);
        context.Warnings.Count.ShouldBe(3);
        context.Warnings.ShouldAllBe(w => w.Contains("AES-256 to XOR", StringComparison.Ordinal) && w.Contains("browser-wasm", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DefaultProfileKeepsVirtualization()
    {
        var settings = new ObfySettings { Virtualization = { Enabled = true } };
        RuntimeProfileGating.Apply(settings, PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings));
        settings.Virtualization.Enabled.ShouldBeTrue();
        RuntimeProfileGating.AllowsManagedVm(RuntimeProfile.Default).ShouldBeTrue();
    }

    [Theory]
    [InlineData(RuntimeProfile.NativeAot, "NativeAOT")]
    [InlineData(RuntimeProfile.UnityIl2Cpp, "Unity IL2CPP")]
    [InlineData(RuntimeProfile.BlazorWasm, "Blazor WebAssembly")]
    public void Apply_DisablesAntiTamperOnRestrictedProfiles(RuntimeProfile profile, string label)
    {
        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            Protection = { AntiTamper = { Enabled = true } }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        settings.Protection.AntiTamper.Enabled.ShouldBeFalse();
        context.Warnings.ShouldContain(w =>
            w.Contains("Anti-tamper disabled", StringComparison.OrdinalIgnoreCase) &&
            w.Contains(label) &&
            w.Contains("IL DLL on disk", StringComparison.OrdinalIgnoreCase));
        RuntimeProfileGating.AllowsAntiTamper(profile).ShouldBeFalse();
    }

    [Fact]
    public void Apply_DefaultProfileKeepsAntiTamper()
    {
        var settings = new ObfySettings { Protection = { AntiTamper = { Enabled = true } } };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        settings.Protection.AntiTamper.Enabled.ShouldBeTrue();
        context.Warnings.ShouldBeEmpty();
        RuntimeProfileGating.AllowsAntiTamper(RuntimeProfile.Default).ShouldBeTrue();
    }

    [Fact]
    public void Apply_WarnsWhenProxyExternalIsOnWithoutReferenceProxy()
    {
        var settings = new ObfySettings
        {
            Protection = { ProxyExternalCalls = true, ReferenceProxy = false }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        context.Warnings.ShouldContain(w => w.Contains("proxyExternalCalls is ignored", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Apply_WarnsWhenLazyMethodEncryptionIsOnWithoutMethodEncryption()
    {
        var settings = new ObfySettings
        {
            Protection = { LazyMethodEncryption = true, MethodEncryption = false }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        context.Warnings.ShouldContain(w => w.Contains("lazyMethodEncryption is ignored", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Apply_WarnsWhenAntiDebugStealthIsOnWithoutAntiDebug()
    {
        var settings = new ObfySettings
        {
            Protection = { AntiDebugStealth = true, AntiDebug = false }
        };
        var context = PipelineContext.ForAssembly(new dnlib.DotNet.ModuleDefUser("t"), settings);

        RuntimeProfileGating.Apply(settings, context);

        context.Warnings.ShouldContain(w => w.Contains("antiDebugStealth is ignored", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SettingsPreparer_TryPrepare_ClonesAppliesLevelValidatesAndGatesWithoutMutatingInput()
    {
        var original = new ObfySettings
        {
            Level = Obfy.Core.Models.ObfuscationLevel.Aggressive,
            RuntimeProfile = RuntimeProfile.NativeAot
        };

        var ok = Obfy.Core.Services.SettingsPreparer.TryPrepare(
            original,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            out var prepared,
            out var warnings,
            out var failure);

        ok.ShouldBeTrue();
        failure.ShouldBeNull();
        prepared.ShouldNotBeNull();
        prepared.ShouldNotBeSameAs(original);

        // Original caller instance was not mutated.
        original.ControlFlow.Enabled.ShouldBeFalse();
        original.Protection.AntiTamper.Enabled.ShouldBeFalse();

        // Prepared clone had Aggressive applied and NativeAOT-incompatible protections gated off with warnings.
        prepared.ControlFlow.Enabled.ShouldBeTrue();
        prepared.Protection.AntiDump.ShouldBeFalse();
        prepared.Protection.MethodEncryption.ShouldBeFalse();
        prepared.Protection.AntiTamper.Enabled.ShouldBeFalse();
        warnings.ShouldContain(w => w.Contains("Anti-dump disabled", StringComparison.OrdinalIgnoreCase));
        warnings.ShouldContain(w => w.Contains("Method encryption disabled", StringComparison.OrdinalIgnoreCase));
        warnings.ShouldContain(w => w.Contains("Anti-tamper disabled", StringComparison.OrdinalIgnoreCase));
    }
}
