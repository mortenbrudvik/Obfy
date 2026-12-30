using Autofac;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Obfuscators;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Services.Reporting;
using Obfy.Core.Services.Solution;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Verifies the Autofac registration in <see cref="ObfuscationModule"/>: everything resolves, every
/// obfuscator has a unique name, and priorities order as documented.
/// </summary>
public class DependencyInjectionTests
{
    private static IContainer BuildContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }

    [Fact]
    public void Module_ResolvesCoreServices()
    {
        using var container = BuildContainer();

        container.Resolve<IObfuscationPipeline>().ShouldNotBeNull();
        container.Resolve<IObfuscationService>().ShouldNotBeNull();
        container.Resolve<IAssemblyProcessor>().ShouldNotBeNull();
        container.Resolve<ISourceProcessor>().ShouldNotBeNull();
        container.Resolve<IAssemblyMerger>().ShouldNotBeNull();
        container.Resolve<IReportService>().ShouldNotBeNull();
    }

    [Fact]
    public void Module_RegistersAllObfuscators_WithUniqueNames()
    {
        using var container = BuildContainer();

        var obfuscators = container.Resolve<IEnumerable<IObfuscator>>().ToList();

        // 18 assembly + 6 source obfuscators are registered.
        obfuscators.Count.ShouldBe(24);

        var names = obfuscators.Select(o => o.Name).ToList();
        names.Distinct().Count().ShouldBe(names.Count); // Name is the identity used in errors/stats

        obfuscators.ShouldContain(o => o.Name == "StringEncryption");
        obfuscators.ShouldContain(o => o.Name == "LicenseEnforcement");
        obfuscators.ShouldContain(o => o.Name == "ShelfLife");
        obfuscators.ShouldContain(o => o.Name == "AntiTamper");
        obfuscators.ShouldContain(o => o.Name == "AntiDump");
        obfuscators.ShouldContain(o => o.Name == "ReferenceProxy");
        obfuscators.ShouldContain(o => o.Name == "MethodEncryption");
        obfuscators.ShouldContain(o => o.Name == "DependencyEmbedding");
        obfuscators.ShouldContain(o => o.Name == "Watermark");
        obfuscators.ShouldContain(o => o.Name == "NativeOffload");
        obfuscators.ShouldContain(o => o.Name == "Virtualization");
        obfuscators.ShouldContain(o => o.Name == "SourceStringEncryption");
        obfuscators.ShouldContain(o => o.Name == "SourceConstantEncryption");
        obfuscators.ShouldContain(o => o.Name == "SourceAntiDebug");
        obfuscators.ShouldContain(o => o.Name == "SourceControlFlow");
        obfuscators.ShouldContain(o => o.Name == "SourceSymbolRenaming");
        obfuscators.ShouldContain(o => o.Name == "SourceMetadataRemoval");
    }

    [Fact]
    public void Module_ObfuscatorPriorities_MatchDocumentedPhases()
    {
        using var container = BuildContainer();

        var byName = container.Resolve<IEnumerable<IObfuscator>>().ToDictionary(o => o.Name, o => o.Priority);

        byName["StringEncryption"].ShouldBe((int)ObfuscationPhase.StringEncryption);
        byName["AntiDecompiler"].ShouldBe((int)ObfuscationPhase.AntiDecompiler);
        byName["Watermark"].ShouldBe((int)ObfuscationPhase.Watermark);
        byName["AntiTamper"].ShouldBe((int)ObfuscationPhase.AntiTamper);
        byName["SymbolRenaming"].ShouldBe((int)ObfuscationPhase.SymbolRenaming);
        byName["MetadataRemoval"].ShouldBe((int)ObfuscationPhase.MetadataRemoval);

        // String encryption must run before symbol renaming, which must run before metadata cleanup.
        byName["StringEncryption"].ShouldBeLessThan(byName["SymbolRenaming"]);
        byName["AntiDecompiler"].ShouldBeLessThan(byName["Watermark"]);
        byName["Watermark"].ShouldBeLessThan(byName["AntiTamper"]);
        byName["SymbolRenaming"].ShouldBeLessThan(byName["MetadataRemoval"]);
    }

    [Fact]
    public void Module_NameGenerator_IsInstancePerLifetimeScope()
    {
        using var container = BuildContainer();
        using var first = container.BeginLifetimeScope();
        using var second = container.BeginLifetimeScope();

        first.Resolve<Obfy.Core.Utilities.INameGenerator>()
            .ShouldNotBeSameAs(second.Resolve<Obfy.Core.Utilities.INameGenerator>());
        first.Resolve<IObfuscationPipeline>()
            .ShouldNotBeSameAs(second.Resolve<IObfuscationPipeline>());
    }

    [Fact]
    public void Module_ClosedSetProcessor_IsInstancePerLifetimeScope()
    {
        using var container = BuildContainer();
        using var first = container.BeginLifetimeScope();
        using var second = container.BeginLifetimeScope();

        first.Resolve<IClosedSetProcessor>()
            .ShouldNotBeSameAs(second.Resolve<IClosedSetProcessor>());
    }

    [Fact]
    public void Module_RunScopeFactory_CreatesFreshPerRunScopes()
    {
        using var container = BuildContainer();
        var factory = container.Resolve<IObfuscationRunScopeFactory>();

        using var first = factory.CreateScope();
        using var second = factory.CreateScope();

        first.ShouldNotBeSameAs(second);
        first.Pipeline.ShouldNotBeSameAs(second.Pipeline);
        first.ClosedSetProcessor.ShouldNotBeSameAs(second.ClosedSetProcessor);
    }

    [Fact]
    public async Task Module_ObfuscationService_ResetsNamingStateBetweenRuns_NotCaptive()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-di-scope-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var inputA = Obfy.Tests.CoreServices.CoreServicesTestSupport.CompileLibrary(
                dir, "FirstLib", "public class Alpha { internal static int Hidden() => 1; }");
            var inputB = Obfy.Tests.CoreServices.CoreServicesTestSupport.CompileLibrary(
                dir, "SecondLib", "public class Beta { internal static int Hidden() => 2; }");
            var outA = Path.Combine(dir, "FirstLib.obf.dll");
            var outB = Path.Combine(dir, "SecondLib.obf.dll");

            var settings = Obfy.Tests.CoreServices.CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.PreservePublicApi = false;
            settings.SymbolRenaming.Mode = Obfy.Core.Models.NamingMode.Sequential;

            using var container = BuildContainer();
            var service = container.Resolve<IObfuscationService>();

            var resA = await service.ObfuscateAsync(inputA, outA, settings);
            var resB = await service.ObfuscateAsync(inputB, outB, settings);

            resA.Success.ShouldBeTrue(resA.ErrorMessage);
            resB.Success.ShouldBeTrue(resB.ErrorMessage);
            resA.SymbolMap["Type:Alpha"].ShouldBe(resB.SymbolMap["Type:Beta"]);
        }
        finally
        {
            Obfy.Tests.CoreServices.CoreServicesTestSupport.DeleteQuietly(dir);
        }
    }
}
