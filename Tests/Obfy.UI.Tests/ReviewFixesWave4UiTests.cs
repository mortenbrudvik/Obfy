using System.IO;
using Autofac;
using Logging.Core.Configuration;
using Microsoft.Extensions.Hosting;
using Obfy.App.Services;
using Obfy.UI.DependencyInjection;
using Shouldly;

namespace Obfy.UI.Tests;

public class ReviewFixesWave4UiTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveExplorerLogDirectory_WhenUnpackaged_ReturnsLogDirectory(string? packageFamilyName)
    {
        var probed = false;

        var resolved = LoggingConfiguration.ResolveExplorerLogDirectory(
            packageFamilyName,
            @"C:\Users\Test\AppData\Local",
            _ =>
            {
                probed = true;
                return true;
            });

        resolved.ShouldBe(LoggingConfiguration.LogDirectory);
        probed.ShouldBeFalse();
    }

    [Fact]
    public void ResolveExplorerLogDirectory_WhenPackagedAndVirtualizedDirectoryExists_ReturnsVirtualizedDirectory()
    {
        const string localAppData = @"C:\Users\Test\AppData\Local";
        const string packageFamilyName = "MortenBrudvik.Obfy_abc123";
        var expected = Path.Combine(
            localAppData,
            "Packages",
            packageFamilyName,
            "LocalCache",
            "Local",
            "Obfy",
            "Logs");

        string? probedPath = null;
        var resolved = LoggingConfiguration.ResolveExplorerLogDirectory(
            packageFamilyName,
            localAppData,
            path =>
            {
                probedPath = path;
                return string.Equals(path, expected, StringComparison.Ordinal);
            });

        probedPath.ShouldBe(expected);
        resolved.ShouldBe(expected);
    }

    [Fact]
    public void ResolveExplorerLogDirectory_WhenPackagedAndVirtualizedDirectoryMissing_FallsBackToLogDirectory()
    {
        const string localAppData = @"C:\Users\Test\AppData\Local";
        const string packageFamilyName = "MortenBrudvik.Obfy_abc123";
        var expectedVirtualized = Path.Combine(
            localAppData,
            "Packages",
            packageFamilyName,
            "LocalCache",
            "Local",
            "Obfy",
            "Logs");

        string? probedPath = null;
        var resolved = LoggingConfiguration.ResolveExplorerLogDirectory(
            packageFamilyName,
            localAppData,
            path =>
            {
                probedPath = path;
                return false;
            });

        probedPath.ShouldBe(expectedVirtualized);
        resolved.ShouldBe(LoggingConfiguration.LogDirectory);
    }

    [Fact]
    public void ResolveExplorerLogDirectory_LiveUnpackagedRunner_ReturnsLogDirectoryWithoutThrowing()
    {
        var expectedDefault = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Obfy",
            "Logs");

        LoggingConfiguration.LogDirectory.ShouldBe(expectedDefault);
        LoggingConfiguration.ResolveExplorerLogDirectory().ShouldBe(LoggingConfiguration.LogDirectory);
    }

    private sealed class FakeHost(Func<CancellationToken, Task> onStop) : IHost
    {
        public int DisposeCalls { get; private set; }

        public IServiceProvider Services => throw new NotSupportedException();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => onStop(cancellationToken);

        public void Dispose() => DisposeCalls++;
    }

    [Fact]
    public void ShutdownHost_AlwaysDisposesHost_EvenWhenStopTimesOut()
    {
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost(_ => blocker.Task);
        var logged = new List<Exception>();

        try
        {
            App.ShutdownHost(host, TimeSpan.FromMilliseconds(30), (ex, _) => logged.Add(ex));

            host.DisposeCalls.ShouldBe(1);
            logged.ShouldContain(ex => ex is TimeoutException);
        }
        finally
        {
            blocker.TrySetResult();
        }
    }

    [Fact]
    public void ShutdownHost_AlwaysDisposesHost_EvenWhenStopThrows()
    {
        var host = new FakeHost(_ => throw new InvalidOperationException("stop failure"));
        var logged = new List<Exception>();

        App.ShutdownHost(host, TimeSpan.FromSeconds(1), (ex, _) => logged.Add(ex));

        host.DisposeCalls.ShouldBe(1);
        logged.ShouldNotBeEmpty();
    }

    [Fact]
    public void HybridBootstrap_RegistersSharedBoundedPathProbe()
    {
        using var container = HybridBootstrap.BuildContainer();

        var first = container.Resolve<IPathProbe>();
        var second = container.Resolve<IPathProbe>();

        first.ShouldBeOfType<BoundedPathProbe>();
        second.ShouldBeSameAs(first);
    }
}
