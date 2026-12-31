using Autofac;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Extensions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Shouldly;

namespace Obfy.Tests.Extensions;

public class ObfuscationExtensionLoaderTests
{
    [Fact]
    public void LoadFromAssemblies_FindsSampleExtension()
    {
        var results = ObfuscationExtensionLoader.LoadFromAssemblies(
            [typeof(SampleNoopExtension).Assembly],
            requireExtensionAttribute: true);

        var loaded = results.Where(r => r.Success).ToList();
        loaded.Count.ShouldBe(1);
        var extension = loaded[0].Extension;
        extension.ShouldNotBeNull();
        extension.Id.ShouldBe("obfy.sample.noop");
        extension.DisplayName.ShouldContain("No-Op");
        extension.Settings.Count.ShouldBe(1);
        extension.Settings[0].Key.ShouldBe("extensions.sampleNoop.enabled");
    }

    [Fact]
    public void LoadFromAssemblies_WithoutAttribute_CanStillLoadWhenOptional()
    {
        var results = ObfuscationExtensionLoader.LoadFromAssemblies(
            [typeof(SampleNoopExtension).Assembly],
            requireExtensionAttribute: false);

        results.ShouldContain(r => r.Success && r.Extension!.Id == "obfy.sample.noop");
    }

    [Fact]
    public void LoadFromDirectory_MissingDirectory_ReturnsEmpty()
    {
        var missing = Path.Combine(Path.GetTempPath(), "obfy-ext-missing-" + Guid.NewGuid().ToString("N"));
        var results = ObfuscationExtensionLoader.LoadFromDirectory(missing);
        results.ShouldBeEmpty();
    }

    [Fact]
    public void LoadFromPath_MissingFile_IsSkipped()
    {
        var missing = Path.Combine(Path.GetTempPath(), "MissingObfyExtension-" + Guid.NewGuid().ToString("N") + ".dll");
        var results = ObfuscationExtensionLoader.LoadFromPath(missing);
        results.Count.ShouldBe(1);
        results[0].Success.ShouldBeFalse();
        results[0].Message.ShouldNotBeNull();
        results[0].Message.ShouldContain("was not found");
    }

    [Fact]
    public void LoadFromAssemblies_SkipsIncompatibleApiVersion()
    {
        var results = ObfuscationExtensionLoader.LoadFromAssemblies(
            [typeof(FutureApiExtension).Assembly],
            requireExtensionAttribute: false);

        // SampleNoop still loads; FutureApiExtension is skipped for API mismatch.
        results.ShouldContain(r => r.Success && r.Extension!.Id == "obfy.sample.noop");
        results.ShouldContain(r =>
            !r.Success
            && r.Message != null
            && r.Message.Contains("requires Obfy.Core extension API", StringComparison.Ordinal));
    }

    [Fact]
    public void RegisterExtensions_AddsObfuscatorToPipeline_WithoutChangingDefaultModule()
    {
        using var baseline = BuildDefaultContainer();
        baseline.Resolve<IEnumerable<IObfuscator>>().Count().ShouldBe(24);

        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();

        var loadResults = ObfuscationExtensionLoader.LoadFromAssemblies(
            [typeof(SampleNoopExtension).Assembly]);
        var registered = ObfuscationExtensionRegistration.RegisterLoadedExtensions(builder, loadResults);
        registered.Count.ShouldBe(1);

        using var container = builder.Build();
        var obfuscators = container.Resolve<IEnumerable<IObfuscator>>().ToList();
        obfuscators.Count.ShouldBe(25);
        obfuscators.ShouldContain(o => o.Name == "SampleNoop" && o.Priority == 26);

        var pipeline = container.Resolve<IObfuscationPipeline>();
        pipeline.Obfuscators.ShouldContain(o => o.Name == "SampleNoop");
    }

    [Fact]
    public async Task Pipeline_WithSampleExtension_RunsNoOpWithoutChangingStatistics()
    {
        // Isolate the sample pass: a full ObfuscationModule pipeline needs a loaded ModuleDef.
        var extension = new SampleNoopExtension();
        var obfuscators = extension.CreateObfuscators(DefaultObfuscationExtensionContextForTests.Instance).ToList();
        obfuscators.Count.ShouldBe(1);

        var pipeline = new ObfuscationPipeline(
            obfuscators,
            NullLogger<ObfuscationPipeline>.Instance);
        var context = new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings { Level = ObfuscationLevel.Custom }
        };

        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.TotalTransformations.ShouldBe(0);
        context.ProcessingTimes.ShouldContain(e => e.ObfuscatorName == "SampleNoop");
    }

    [Fact]
    public void RegisterExtensions_RegistersContributedPePostProcessors_WithoutChangingDefaultModule()
    {
        using var baseline = BuildDefaultContainer();
        var defaultCount = baseline.Resolve<IEnumerable<IPePostProcessor>>().Count();

        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();

        var registered = ObfuscationExtensionRegistration.RegisterExtensions(builder, [new SamplePePostProcessorExtension()]);
        registered.Count.ShouldBe(1);

        using var container = builder.Build();
        var processors = container.Resolve<IEnumerable<IPePostProcessor>>().ToList();
        processors.Count.ShouldBe(defaultCount + 1);
        processors.ShouldContain(p => p is NoopPePostProcessor && p.Order == 25);
    }

    private sealed class DefaultObfuscationExtensionContextForTests : IObfuscationExtensionContext
    {
        public static DefaultObfuscationExtensionContextForTests Instance { get; } = new();
        public ILoggerFactory LoggerFactory { get; } = NullLoggerFactory.Instance;
    }

    private static IContainer BuildDefaultContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build();
    }

    /// <summary>Extension that demands a future API version so the loader skips it.</summary>
    public sealed class FutureApiExtension : IObfuscationExtension
    {
        public string Id => "obfy.test.future-api";
        public string DisplayName => "Future API";
        public Version MinCoreApiVersion => new(99, 0, 0);
        public IReadOnlyList<ObfuscationExtensionSettingDescriptor> Settings => [];
        public IEnumerable<IObfuscator> CreateObfuscators(IObfuscationExtensionContext context) => [];
    }

    private sealed class SamplePePostProcessorExtension : IObfuscationExtension
    {
        public string Id => "obfy.test.pe-post";
        public string DisplayName => "Sample PE Post-Processor";
        public Version MinCoreApiVersion => new(1, 0, 0);
        public IReadOnlyList<ObfuscationExtensionSettingDescriptor> Settings => [];
        public IEnumerable<IObfuscator> CreateObfuscators(IObfuscationExtensionContext context) => [];
        public IEnumerable<IPePostProcessor> CreatePePostProcessors(IObfuscationExtensionContext context) => [new NoopPePostProcessor()];
    }

    private sealed class NoopPePostProcessor : IPePostProcessor
    {
        public int Order => 25;
        public void Process(string pePath, PipelineContext context) { }
    }
}
