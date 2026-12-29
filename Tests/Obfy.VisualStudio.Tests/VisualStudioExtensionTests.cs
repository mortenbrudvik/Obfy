using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Obfy.VisualStudio;
using Obfy.VisualStudio.Services;
using Shouldly;

namespace Obfy.VisualStudio.Tests;

/// <summary>
/// Unit and VSIX packaging integrity tests for the out-of-process Visual Studio 2022/2026 extension
/// (<c>Src/Obfy.VisualStudio</c>).
/// </summary>
public sealed class VisualStudioExtensionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-vs-tests-{Guid.NewGuid():N}");

    public VisualStudioExtensionTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void CliLocator_PrefersExplicitThenEnvThenGlobalToolsThenPath()
    {
        var exeName = OperatingSystem.IsWindows() ? "obfy.exe" : "obfy";
        var explicitExe = Path.Combine(_tempDir, "explicit", exeName);
        var envExe = Path.Combine(_tempDir, "env", exeName);
        var profileRoot = Path.Combine(_tempDir, "profile");
        var toolExe = Path.Combine(profileRoot, ".dotnet", "tools", exeName);
        var pathDir = Path.Combine(_tempDir, "pathdir");
        var pathExe = Path.Combine(pathDir, exeName);

        foreach (var file in new[] { explicitExe, envExe, toolExe, pathExe })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "stub");
        }

        ObfyCliLocator.Resolve(explicitExe, envExe, profileRoot, pathDir).ShouldBe(explicitExe);
        ObfyCliLocator.Resolve(null, envExe, profileRoot, pathDir).ShouldBe(envExe);
        ObfyCliLocator.Resolve(null, "", profileRoot, pathDir).ShouldBe(toolExe);
        ObfyCliLocator.Resolve(null, "", Path.Combine(_tempDir, "empty-profile"), pathDir).ShouldBe(pathExe);
        ObfyCliLocator.Resolve(null, "", Path.Combine(_tempDir, "empty-profile"), "").ShouldBeNull();
    }

    [Fact]
    public void ConfigDiscovery_WalksUpwardAndStopsAtGitBoundary()
    {
        var repo = Path.Combine(_tempDir, "repo");
        var nested = Path.Combine(repo, "Src", "App");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(nested);

        // Config above .git must NOT be picked up across repository boundary.
        File.WriteAllText(Path.Combine(_tempDir, "obfy.json"), "{}");
        var slnInNested = Path.Combine(nested, "App.sln");
        File.WriteAllText(slnInNested, "");
        ObfyConfigDiscovery.FindConfigFile(slnInNested).ShouldBeNull();

        // Config inside repo root IS discovered walking upward from Src/App.
        var repoConfig = Path.Combine(repo, "obfy.json");
        File.WriteAllText(repoConfig, "{}");
        ObfyConfigDiscovery.FindConfigFile(slnInNested).ShouldBe(repoConfig);

        // Config directly beside the solution takes priority.
        var localConfig = Path.Combine(nested, ".obfy.json");
        File.WriteAllText(localConfig, "{}");
        ObfyConfigDiscovery.FindConfigFile(slnInNested).ShouldBe(localConfig);
    }

    [Fact]
    public void CliArguments_BuildsExpectedObfuscateAnalyzeAndDecodeArgs()
    {
        ObfyCliArguments.BuildObfuscate("MyApp.sln", "obfy.json", "out", reproducible: true, seed: "s1")
            .ShouldBe(["MyApp.sln", "-c", "obfy.json", "-o", "out", "--reproducible", "--seed", "s1"]);

        ObfyCliArguments.BuildAnalyze("MyApp.sln", "obfy.json")
            .ShouldBe(["analyze", "MyApp.sln", "-c", "obfy.json"]);

        ObfyCliArguments.BuildDecodeTrace("map.json", "trace.txt", "pdbs")
            .ShouldBe(["decode-trace", "--map", "map.json", "--input", "trace.txt", "--pdb-dir", "pdbs"]);
    }

    [Fact]
    public void StarterConfig_IsValidJsonWithExpectedModernDefaults()
    {
        using var doc = JsonDocument.Parse(ObfyStarterConfig.DefaultJson);
        var root = doc.RootElement;
        root.GetProperty("level").GetString().ShouldBe("Standard");
        root.GetProperty("symbolRenaming").GetProperty("autoDetectFrameworks").GetBoolean().ShouldBeTrue();
        root.GetProperty("symbolRenaming").GetProperty("preserveInternalsVisibleTo").GetBoolean().ShouldBeTrue();
        root.GetProperty("metadata").GetProperty("stripObfyAttributes").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task CliRunner_ExecutesProcessAndStreamsOutput()
    {
        var runner = new ObfyCliRunner();
        var streamed = new List<string>();

        var result = await runner.RunAsync(
            "dotnet",
            ["--version"],
            _tempDir,
            line => streamed.Add(line),
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue(result.StandardError);
        result.ExitCode.ShouldBe(0);
        result.StandardOutput.ShouldNotBeNullOrWhiteSpace();
        streamed.ShouldNotBeEmpty();
    }

    [Fact]
    public void BuiltVsixArchive_ContainsValidManifestLicenseAndAllContributedCommands()
    {
        var repoRoot = FindRepoRoot();
        var vsixPath = FindBuiltVsix(repoRoot);
        File.Exists(vsixPath).ShouldBeTrue($"Expected built VSIX archive at {vsixPath}");

        var expectedVersion = ReadProductVersion(repoRoot);

        using var zip = ZipFile.OpenRead(vsixPath);
        var entries = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        entries.ShouldContain("extension.vsixmanifest");
        entries.ShouldContain("LICENSE");
        entries.ShouldContain("Obfy.VisualStudio.dll");
        entries.ShouldContain(".vsextension/string-resources.json");
        entries.ShouldContain(".vsextension/extension.json");

        // Validate VSIX manifest identity, product version sync, and metadata.
        using (var manifestStream = zip.GetEntry("extension.vsixmanifest")!.Open())
        {
            var doc = XDocument.Load(manifestStream);
            XNamespace ns = "http://schemas.microsoft.com/developer/vsx-schema/2011";
            var metadata = doc.Root!.Element(ns + "Metadata")!;
            var identity = metadata.Element(ns + "Identity")!;

            identity.Attribute("Id")!.Value.ShouldBe(ObfyExtensionEntrypoint.ExtensionId);
            identity.Attribute("Publisher")!.Value.ShouldBe("Obfy Contributors");
            identity.Attribute("Version")!.Value.ShouldStartWith(expectedVersion);
            metadata.Element(ns + "DisplayName")!.Value.ShouldBe("Obfy .NET Obfuscator");
            metadata.Element(ns + "License")!.Value.ShouldBe("LICENSE");
        }

        // Validate generated VisualStudio.Extensibility command & menu contributions.
        using (var extStream = zip.GetEntry(".vsextension/extension.json")!.Open())
        using (var reader = new StreamReader(extStream))
        {
            var extJson = reader.ReadToEnd();
            extJson.ShouldContain("ObfyToolsMenu");
            extJson.ShouldContain("ObfuscateSolutionCommand");
            extJson.ShouldContain("ObfuscateReproducibleCommand");
            extJson.ShouldContain("AnalyzeReflectionRisksCommand");
            extJson.ShouldContain("GenerateConfigCommand");
        }
    }

    private static string FindBuiltVsix(string repoRoot)
    {
        var binRoot = Path.Combine(repoRoot, "Src", "Obfy.VisualStudio", "bin");
        var candidates = Directory.Exists(binRoot)
            ? Directory.GetFiles(binRoot, "Obfy.VisualStudio.vsix", SearchOption.AllDirectories)
            : [];

        candidates.ShouldNotBeEmpty($"No Obfy.VisualStudio.vsix found under {binRoot}");
        return candidates.OrderByDescending(File.GetLastWriteTimeUtc).First();
    }

    private static string ReadProductVersion(string repoRoot)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "version.json")));
        var root = doc.RootElement;
        return $"{root.GetProperty("major").GetInt32()}.{root.GetProperty("minor").GetInt32()}.{root.GetProperty("patch").GetInt32()}";
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
