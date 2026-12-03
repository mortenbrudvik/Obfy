using Shouldly;

namespace Obfy.ScenarioTests;

/// <summary>
/// When a target framework cannot be built or run here, the scenario cases for it are skipped with the reason shown
/// (never failed, never silently passed); the framework the tests run on is never skipped.
/// </summary>
public class SdkRuntimeSkipTests
{
    private const string FakeFramework = "net499"; // 4.9.9: no targeting pack and no package can exist for it

    [Fact]
    public void TheFrameworkTheTestsRunOn_IsNeverSkipped()
    {
        InstalledRuntimes.SkipReason($"net{Environment.Version.Major}.0", windowsOnly: false).ShouldBeNull();
    }

    [Fact]
    public void TheFrameworkTheTestsRunOn_IsReportedAsInstalled()
    {
        InstalledRuntimes.Has($"net{Environment.Version.Major}.0").ShouldBeTrue();
    }

    [Fact]
    public void ReadRuntimeListFromSharedDirectory_ParsesVersionDirectories_AndIgnoresOtherEntries()
    {
        var sharedDir = NewDirectory("obfy-shared-");
        try
        {
            Directory.CreateDirectory(Path.Combine(sharedDir, "98.0.5"));
            Directory.CreateDirectory(Path.Combine(sharedDir, "97.0.0-preview.1.25120.3"));
            Directory.CreateDirectory(Path.Combine(sharedDir, "not-a-version"));
            File.WriteAllText(Path.Combine(sharedDir, "96.0.0"), string.Empty);

            var list = InstalledRuntimes.ReadRuntimeListFromSharedDirectory(sharedDir);

            list.ShouldNotBeNull();
            var lines = list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            lines.Length.ShouldBe(2);
            lines[0].ShouldBe("Microsoft.NETCore.App 97.0.0-preview.1.25120.3");
            lines[1].ShouldBe("Microsoft.NETCore.App 98.0.5");

            InstalledRuntimes.Has("net98.0", () => list).ShouldBeTrue();
            InstalledRuntimes.Has("net97.0", () => list).ShouldBeTrue();
            InstalledRuntimes.Has("net96.0", () => list).ShouldBeFalse();
            InstalledRuntimes.Has("net95.0", () => list).ShouldBeFalse();
        }
        finally
        {
            ScenarioHarness.TryDelete(sharedDir);
        }
    }

    [Fact]
    public void ReadRuntimeListFromSharedDirectory_ReturnsNull_WhenDirectoryIsMissingOrHasNoVersions()
    {
        InstalledRuntimes.ReadRuntimeListFromSharedDirectory(null).ShouldBeNull();
        InstalledRuntimes.ReadRuntimeListFromSharedDirectory(
            Path.Combine(Path.GetTempPath(), "obfy-missing-" + Guid.NewGuid().ToString("N"))).ShouldBeNull();

        var emptyDir = NewDirectory("obfy-shared-");
        try
        {
            Directory.CreateDirectory(Path.Combine(emptyDir, "not-a-version"));
            InstalledRuntimes.ReadRuntimeListFromSharedDirectory(emptyDir).ShouldBeNull();
        }
        finally
        {
            ScenarioHarness.TryDelete(emptyDir);
        }
    }

    [Fact]
    public void ReadRuntimeList_RetriesOnceAndFallsBackToSharedDirectory()
    {
        InstalledRuntimes.ListRuntimesTimeoutMs.ShouldBe(60_000);

        var attempts = 0;
        var retried = InstalledRuntimes.ReadRuntimeList(() =>
        {
            attempts++;
            return attempts == 1
                ? throw new TimeoutException("simulated timeout")
                : new ScenarioHarness.ProcessResult(0, "Microsoft.NETCore.App 98.0.5\n", string.Empty);
        }, sharedDirectory: null);

        attempts.ShouldBe(2);
        retried.ShouldBe("Microsoft.NETCore.App 98.0.5\n");

        var sharedDir = NewDirectory("obfy-shared-");
        try
        {
            Directory.CreateDirectory(Path.Combine(sharedDir, "99.0.1"));

            var fallbackAttempts = 0;
            var fallback = InstalledRuntimes.ReadRuntimeList(() =>
            {
                fallbackAttempts++;
                return new ScenarioHarness.ProcessResult(1, string.Empty, "boom");
            }, sharedDir);

            fallbackAttempts.ShouldBe(2);
            fallback.ShouldBe("Microsoft.NETCore.App 99.0.1");

            var failing = InstalledRuntimes.ReadRuntimeList(
                () => throw new TimeoutException("still timed out"),
                Path.Combine(Path.GetTempPath(), "obfy-missing-" + Guid.NewGuid().ToString("N")));

            failing.ShouldBeNull();
        }
        finally
        {
            ScenarioHarness.TryDelete(sharedDir);
        }
    }

    [Fact]
    public void ANetFrameworkTarget_WithoutReferenceAssemblies_IsSkippedWithTheReason()
    {
        var empty = NewDirectory();
        using (new NuGetCache(empty))
        {
            InstalledRuntimes.HasNetFrameworkReferenceAssemblies(FakeFramework).ShouldBeFalse();

            var reason = InstalledRuntimes.SkipReason(FakeFramework, windowsOnly: false);

            reason.ShouldNotBeNull();
            if (OperatingSystem.IsWindows())
                reason.ShouldContain("reference assemblies");
        }
    }

    [Fact]
    public void ANetFrameworkTarget_WithItsReferenceAssembliesInTheNuGetCache_IsNotSkipped()
    {
        var cache = NewDirectory();
        var versionDirectory = Path.Combine(
            cache, "microsoft.netframework.referenceassemblies." + FakeFramework, "1.0.0", "build", ".NETFramework", "v4.9.9");
        Directory.CreateDirectory(versionDirectory);
        File.WriteAllBytes(Path.Combine(versionDirectory, "mscorlib.dll"), Array.Empty<byte>());

        using (new NuGetCache(cache))
        {
            InstalledRuntimes.HasNetFrameworkReferenceAssemblies(FakeFramework).ShouldBeTrue();
            if (OperatingSystem.IsWindows())
                InstalledRuntimes.SkipReason(FakeFramework, windowsOnly: false).ShouldBeNull();
        }
    }

    private static string NewDirectory(string prefix = "obfy-nuget-")
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Points NUGET_PACKAGES at a directory for the duration of a test (tests do not run in parallel).</summary>
    private sealed class NuGetCache : IDisposable
    {
        private readonly string? _previous = Environment.GetEnvironmentVariable("NUGET_PACKAGES");

        public NuGetCache(string directory) => Environment.SetEnvironmentVariable("NUGET_PACKAGES", directory);

        public void Dispose() => Environment.SetEnvironmentVariable("NUGET_PACKAGES", _previous);
    }
}
