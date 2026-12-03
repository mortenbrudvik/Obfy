using Moq;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Pipeline;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Obfy.Tests;

public class ObfuscationPipelineTests
{
    [Fact]
    public async Task ExecuteAsync_WithNoObfuscators_ReturnsSuccess()
    {
        // Arrange
        var logger = new Mock<ILogger<ObfuscationPipeline>>();
        var pipeline = new ObfuscationPipeline([], logger.Object);
        var context = new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        };

        // Act
        var result = await pipeline.ExecuteAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.TotalTransformations.ShouldBe(0);
    }

    [Fact]
    public async Task ExecuteAsync_WithEnabledObfuscator_ExecutesObfuscator()
    {
        // Arrange
        var logger = new Mock<ILogger<ObfuscationPipeline>>();
        var obfuscator = new Mock<IObfuscator>();
        obfuscator.Setup(o => o.Name).Returns("Test");
        obfuscator.Setup(o => o.Priority).Returns(10);
        obfuscator.Setup(o => o.SupportsTargetType(TargetType.Assembly)).Returns(true);
        obfuscator.Setup(o => o.IsEnabled(It.IsAny<ObfySettings>())).Returns(true);
        obfuscator.Setup(o => o.ObfuscateAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ObfuscationResult.Successful(new ObfuscationStatistics { StringsEncrypted = 5 }));

        var pipeline = new ObfuscationPipeline([obfuscator.Object], logger.Object);
        var context = new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        };

        // Act
        var result = await pipeline.ExecuteAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        obfuscator.Verify(o => o.ObfuscateAsync(context, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_WithDisabledObfuscator_SkipsObfuscator()
    {
        // Arrange
        var logger = new Mock<ILogger<ObfuscationPipeline>>();
        var obfuscator = new Mock<IObfuscator>();
        obfuscator.Setup(o => o.Name).Returns("Test");
        obfuscator.Setup(o => o.SupportsTargetType(TargetType.Assembly)).Returns(true);
        obfuscator.Setup(o => o.IsEnabled(It.IsAny<ObfySettings>())).Returns(false);

        var pipeline = new ObfuscationPipeline([obfuscator.Object], logger.Object);
        var context = new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        };

        // Act
        var result = await pipeline.ExecuteAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        obfuscator.Verify(o => o.ObfuscateAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Obfuscators_ShouldBeOrderedByPriority()
    {
        // Arrange
        var logger = new Mock<ILogger<ObfuscationPipeline>>();

        var low = new Mock<IObfuscator>();
        low.Setup(o => o.Priority).Returns(10);
        low.Setup(o => o.Name).Returns("Low");

        var high = new Mock<IObfuscator>();
        high.Setup(o => o.Priority).Returns(90);
        high.Setup(o => o.Name).Returns("High");

        var medium = new Mock<IObfuscator>();
        medium.Setup(o => o.Priority).Returns(50);
        medium.Setup(o => o.Name).Returns("Medium");

        // Act
        var pipeline = new ObfuscationPipeline([high.Object, low.Object, medium.Object], logger.Object);

        // Assert
        pipeline.Obfuscators[0].Name.ShouldBe("Low");
        pipeline.Obfuscators[1].Name.ShouldBe("Medium");
        pipeline.Obfuscators[2].Name.ShouldBe("High");
    }

    [Fact]
    public async Task ExecuteAsync_WhenObfuscatorReturnsFailed_StopsAndFailsClosed()
    {
        var first = EnabledObfuscator("First", 10, ObfuscationResult.Failed("nope"));
        var second = EnabledObfuscator("Second", 20, ObfuscationResult.Successful(new ObfuscationStatistics()));

        var pipeline = new ObfuscationPipeline([first.Object, second.Object], new Mock<ILogger<ObfuscationPipeline>>().Object);
        var result = await pipeline.ExecuteAsync(new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("First");
        result.ErrorMessage!.ShouldContain("nope");
        second.Verify(o => o.ObfuscateAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_WhenObfuscatorThrows_FailsClosed()
    {
        var obfuscator = EnabledObfuscator("Boom", 10, ObfuscationResult.Successful(new ObfuscationStatistics()));
        obfuscator.Setup(o => o.ObfuscateAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("exploded"));

        var pipeline = new ObfuscationPipeline([obfuscator.Object], new Mock<ILogger<ObfuscationPipeline>>().Object);
        var result = await pipeline.ExecuteAsync(new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("exploded");
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        var obfuscator = EnabledObfuscator("Slow", 10, ObfuscationResult.Successful(new ObfuscationStatistics()));
        obfuscator.Setup(o => o.ObfuscateAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var pipeline = new ObfuscationPipeline([obfuscator.Object], new Mock<ILogger<ObfuscationPipeline>>().Object);
        var context = new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        };

        await Should.ThrowAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context));
    }

    [Fact]
    public async Task ExecuteAsync_SkipsObfuscatorsThatDoNotSupportTargetType()
    {
        var obfuscator = new Mock<IObfuscator>();
        obfuscator.Setup(o => o.Name).Returns("SourceOnly");
        obfuscator.Setup(o => o.SupportsTargetType(TargetType.Assembly)).Returns(false);
        obfuscator.Setup(o => o.IsEnabled(It.IsAny<ObfySettings>())).Returns(true);

        var pipeline = new ObfuscationPipeline([obfuscator.Object], new Mock<ILogger<ObfuscationPipeline>>().Object);
        var result = await pipeline.ExecuteAsync(new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        });

        result.Success.ShouldBeTrue();
        obfuscator.Verify(o => o.ObfuscateAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecutePhaseRangeAsync_RunsOnlyInclusiveMinToExclusiveMax_AndWarnsInapplicableOnce()
    {
        var pre = EnabledObfuscator("Pre", 10, ObfuscationResult.Successful(new ObfuscationStatistics { StringsEncrypted = 1 }));
        var mid = EnabledObfuscator("Mid", 50, ObfuscationResult.Successful(new ObfuscationStatistics { TypesRenamed = 2 }));
        var post = EnabledObfuscator("Post", 90, ObfuscationResult.Successful(new ObfuscationStatistics { MetadataItemsRemoved = 3 }));

        var sourceCounterpart = new Mock<IObfuscator>();
        sourceCounterpart.Setup(o => o.Name).Returns("SourceMid");
        sourceCounterpart.Setup(o => o.Priority).Returns(50);
        sourceCounterpart.Setup(o => o.SupportsTargetType(TargetType.Assembly)).Returns(false);
        sourceCounterpart.Setup(o => o.IsEnabled(It.IsAny<ObfySettings>())).Returns(true);

        var sourceOnly = new Mock<IObfuscator>();
        sourceOnly.Setup(o => o.Name).Returns("SourceOnly");
        sourceOnly.Setup(o => o.Priority).Returns(77);
        sourceOnly.Setup(o => o.SupportsTargetType(TargetType.Assembly)).Returns(false);
        sourceOnly.Setup(o => o.IsEnabled(It.IsAny<ObfySettings>())).Returns(true);

        var pipeline = new ObfuscationPipeline(
            [post.Object, sourceOnly.Object, mid.Object, sourceCounterpart.Object, pre.Object],
            new Mock<ILogger<ObfuscationPipeline>>().Object);
        var context = new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Settings = new ObfySettings()
        };

        var phase1 = await pipeline.ExecutePhaseRangeAsync(context, int.MinValue, 50);
        phase1.Success.ShouldBeTrue();
        pre.Verify(o => o.ObfuscateAsync(context, It.IsAny<CancellationToken>()), Times.Once);
        mid.Verify(o => o.ObfuscateAsync(context, It.IsAny<CancellationToken>()), Times.Never);
        post.Verify(o => o.ObfuscateAsync(context, It.IsAny<CancellationToken>()), Times.Never);

        var phase3 = await pipeline.ExecutePhaseRangeAsync(context, 51, int.MaxValue);
        phase3.Success.ShouldBeTrue();
        post.Verify(o => o.ObfuscateAsync(context, It.IsAny<CancellationToken>()), Times.Once);
        mid.Verify(o => o.ObfuscateAsync(context, It.IsAny<CancellationToken>()), Times.Never);

        // SourceMid shares priority 50 with enabled assembly obfuscator Mid, so only SourceOnly warns, and only once.
        context.Warnings.Count.ShouldBe(1);
        context.Warnings[0].ShouldContain("SourceOnly");
        context.Warnings[0].ShouldNotContain("SourceMid");
        context.ProcessingTimes.Select(p => p.ObfuscatorName).ShouldBe(["Pre", "Post"]);
        context.Statistics.StringsEncrypted.ShouldBe(1);
        context.Statistics.MetadataItemsRemoved.ShouldBe(3);
    }

    private static Mock<IObfuscator> EnabledObfuscator(string name, int priority, ObfuscationResult result)
    {
        var obfuscator = new Mock<IObfuscator>();
        obfuscator.Setup(o => o.Name).Returns(name);
        obfuscator.Setup(o => o.Priority).Returns(priority);
        obfuscator.Setup(o => o.SupportsTargetType(TargetType.Assembly)).Returns(true);
        obfuscator.Setup(o => o.IsEnabled(It.IsAny<ObfySettings>())).Returns(true);
        obfuscator.Setup(o => o.ObfuscateAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return obfuscator;
    }
}
