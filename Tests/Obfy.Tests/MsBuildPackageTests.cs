using System.Text.Json;
using System.Xml.Linq;
using Shouldly;

namespace Obfy.Tests;

public class MsBuildPackageTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string PackageDir = Path.Combine(RepoRoot, "Src", "Obfy.MSBuild");
    private static readonly string ProjectPath = Path.Combine(PackageDir, "Obfy.MSBuild.csproj");
    private static readonly string BuildPropsPath = Path.Combine(PackageDir, "build", "Obfy.MSBuild.props");
    private static readonly string BuildTargetsPath = Path.Combine(PackageDir, "build", "Obfy.MSBuild.targets");
    private static readonly string TransitivePropsPath = Path.Combine(PackageDir, "buildTransitive", "Obfy.MSBuild.props");
    private static readonly string TransitiveTargetsPath = Path.Combine(PackageDir, "buildTransitive", "Obfy.MSBuild.targets");
    private static readonly string ReadmePath = Path.Combine(PackageDir, "README.md");
    private static readonly string LockFilePath = Path.Combine(PackageDir, "packages.lock.json");

    private static readonly string[] VersionProperties =
    [
        "Version", "VersionPrefix", "AssemblyVersion", "FileVersion", "InformationalVersion",
        "PackageVersion", "ApplicationVersion"
    ];

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"obfy-msbuild-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void ProjectFile_ConfiguresPackageMetadataDevelopmentDependencyAndNoHardcodedVersion()
    {
        File.Exists(ProjectPath).ShouldBeTrue(ProjectPath);
        File.Exists(ReadmePath).ShouldBeTrue(ReadmePath);
        File.Exists(LockFilePath).ShouldBeTrue(LockFilePath);

        var doc = XDocument.Load(ProjectPath);
        var root = doc.Root.ShouldNotBeNull();

        GetProperty(root, "PackageId").ShouldBe("Obfy.MSBuild");
        GetProperty(root, "TargetFramework").ShouldBe("net10.0");
        GetProperty(root, "IncludeBuildOutput").ShouldBe("false");
        GetProperty(root, "DevelopmentDependency").ShouldBe("true");
        GetProperty(root, "SuppressDependenciesWhenPacking").ShouldBe("true");
        GetProperty(root, "PackageLicenseExpression").ShouldBe("MIT");
        GetProperty(root, "PackageReadmeFile").ShouldBe("README.md");
        GetProperty(root, "Authors").ShouldNotBeNullOrWhiteSpace();
        GetProperty(root, "Description").ShouldNotBeNullOrWhiteSpace();
        GetProperty(root, "PackageTags").ShouldNotBeNullOrWhiteSpace();
        GetProperty(root, "RepositoryType").ShouldBe("git");
        GetProperty(root, "RepositoryUrl").ShouldNotBeNullOrWhiteSpace();
        GetProperty(root, "PackageProjectUrl").ShouldNotBeNullOrWhiteSpace();

        // Must never hardcode a version (version.json via Directory.Build.props is the single authority).
        var hardCodedVersions = root.Descendants()
            .Where(e => e.Parent?.Name.LocalName == "PropertyGroup" && VersionProperties.Contains(e.Name.LocalName))
            .Where(e => !e.Value.Contains("$(", StringComparison.Ordinal))
            .ToList();
        hardCodedVersions.ShouldBeEmpty();

        // No inline PackageReference versions (and no PackageReference needed at all).
        root.Descendants("PackageReference").ShouldBeEmpty();

        // ProjectReference to Obfy.Console must not leak into consumer compile/runtime assets.
        var consoleRef = root.Descendants("ProjectReference").ShouldHaveSingleItem();
        consoleRef.Attribute("Include")?.Value.ShouldContain("Obfy.Console.csproj");
        consoleRef.Attribute("ReferenceOutputAssembly")?.Value.ShouldBe("false");
        consoleRef.Attribute("PrivateAssets")?.Value.ShouldBe("all");

        // All build/buildTransitive files and README must be packed.
        var packedNones = root.Descendants("None")
            .Where(n => string.Equals(n.Attribute("Pack")?.Value, "true", StringComparison.OrdinalIgnoreCase))
            .Select(n => (Include: n.Attribute("Include")?.Value?.Replace('\\', '/'), Path: n.Attribute("PackagePath")?.Value?.Replace('\\', '/')))
            .ToList();

        packedNones.ShouldContain(x => x.Include == "build/Obfy.MSBuild.props" && x.Path == "build/");
        packedNones.ShouldContain(x => x.Include == "build/Obfy.MSBuild.targets" && x.Path == "build/");
        packedNones.ShouldContain(x => x.Include == "buildTransitive/Obfy.MSBuild.props" && x.Path == "buildTransitive/");
        packedNones.ShouldContain(x => x.Include == "buildTransitive/Obfy.MSBuild.targets" && x.Path == "buildTransitive/");
        packedNones.ShouldContain(x => x.Include == "README.md" && x.Path == "/");
    }

    [Fact]
    public void ProjectVersion_EvaluatesFromVersionJsonAndRespectsCommandLineOverride()
    {
        var expected = ReadVersionJson();
        MsBuildEvaluation.Property(RepoRoot, ProjectPath, "Version").ShouldBe(expected);
        MsBuildEvaluation.Property(RepoRoot, ProjectPath, "Version", "-p:Version=9.8.7-rc.1").ShouldBe("9.8.7-rc.1");
    }

    [Fact]
    public void BuildTransitiveFiles_ImportBuildPropsAndTargets()
    {
        var transitiveProps = XDocument.Load(TransitivePropsPath);
        var propsImport = transitiveProps.Root?.Elements("Import").ShouldHaveSingleItem();
        propsImport.ShouldNotBeNull();
        propsImport.Attribute("Project")?.Value.Replace('\\', '/').ShouldBe("../build/Obfy.MSBuild.props");

        var transitiveTargets = XDocument.Load(TransitiveTargetsPath);
        var targetsImport = transitiveTargets.Root?.Elements("Import").ShouldHaveSingleItem();
        targetsImport.ShouldNotBeNull();
        targetsImport.Attribute("Project")?.Value.Replace('\\', '/').ShouldBe("../build/Obfy.MSBuild.targets");
    }

    [Fact]
    public void BuildTargets_DeclaresExpectedGuardsAndStructure()
    {
        var doc = XDocument.Load(BuildTargetsPath);
        var target = doc.Root?.Elements("Target").ShouldHaveSingleItem();
        target.ShouldNotBeNull();

        target.Attribute("Name")?.Value.ShouldBe("ObfyObfuscate");
        target.Attribute("AfterTargets")?.Value.ShouldBe("Build");

        var condition = target.Attribute("Condition")?.Value;
        condition.ShouldNotBeNullOrWhiteSpace();
        condition.ShouldContain("'$(ObfyEnabled)' == 'true'");
        condition.ShouldContain("'$(DesignTimeBuild)' != 'true'");
        condition.ShouldContain("'$(IsCrossTargetingBuild)' != 'true'");
        condition.ShouldContain("Exists('$(TargetPath)')");

        var exec = target.Descendants("Exec").ShouldHaveSingleItem();
        exec.Attribute("Command")?.Value.ShouldBe("$(_ObfyCommand)");
        exec.Attribute("WorkingDirectory")?.Value.ShouldBe("$(MSBuildProjectDirectory)");
    }

    [Fact]
    public void Props_EvaluateOverridableDefaultsByConfiguration()
    {
        var harness = CreateHarnessProject(importTargets: false);

        MsBuildEvaluation.Property(_tempDir, harness, "ObfyEnabled", "-p:Configuration=Debug").ShouldBe("false");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyEnabled", "-p:Configuration=Release").ShouldBe("true");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyEnabled", "-p:Configuration=Release", "-p:ObfyEnabled=false").ShouldBe("false");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyEnabled", "-p:Configuration=Debug", "-p:ObfyEnabled=true").ShouldBe("true");

        MsBuildEvaluation.Property(_tempDir, harness, "ObfyLevel").ShouldBe("Standard");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyLevel", "-p:ObfyLevel=Aggressive").ShouldBe("Aggressive");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyIncremental").ShouldBe("false");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyPreservePublic").ShouldBe("false");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyDryRun").ShouldBe("false");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyVerbose").ShouldBe("false");
        MsBuildEvaluation.Property(_tempDir, harness, "ObfyNoLogo").ShouldBe("true");

        var bundledDll = MsBuildEvaluation.Property(_tempDir, harness, "ObfyBundledToolDll");
        bundledDll.Replace('\\', '/').ShouldEndWith("/tools/net10.0/obfy.dll");
    }

    [Fact]
    public void ObfyObfuscateTarget_PrefersExplicitObfyConfig_ThenLocalObfyJson_ThenObfyLevel()
    {
        var harness = CreateHarnessProject(importTargets: true);
        var targetDll = Path.Combine(_tempDir, "out", "Sample.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(targetDll)!);
        File.WriteAllText(targetDll, "dummy");

        // 1. Neither ObfyConfig nor obfy.json -> uses -l $(ObfyLevel).
        var (exit1, out1) = MsBuildEvaluation.Run(
            _tempDir,
            harness,
            "-t:ObfyObfuscate",
            "-p:Configuration=Release",
            $"-p:TargetPath={targetDll}",
            "-p:ObfyCli=echo OBFY_CMD:");
        exit1.ShouldBe(0, out1);
        var cmd1 = ExtractEchoedCommand(out1);
        cmd1.ShouldContain("-l Standard");
        cmd1.ShouldNotContain(" -c ");
        cmd1.ShouldContain("--no-logo");

        // 2. obfy.json present in project directory -> uses -c "...obfy.json" and omits -l.
        var localConfig = Path.Combine(_tempDir, "obfy.json");
        File.WriteAllText(localConfig, "{}");

        var (exit2, out2) = MsBuildEvaluation.Run(
            _tempDir,
            harness,
            "-t:ObfyObfuscate",
            "-p:Configuration=Release",
            $"-p:TargetPath={targetDll}",
            "-p:ObfyCli=echo OBFY_CMD:");
        exit2.ShouldBe(0, out2);
        var cmd2 = ExtractEchoedCommand(out2).Replace("\"", "");
        cmd2.ShouldContain($"-c {localConfig}");
        cmd2.ShouldNotContain(" -l ");

        // 3. Explicit ObfyConfig overrides local obfy.json and also forwards optional CLI flags.
        var customConfig = Path.Combine(_tempDir, "custom.json");
        File.WriteAllText(customConfig, "{}");

        var (exit3, out3) = MsBuildEvaluation.Run(
            _tempDir,
            harness,
            "-t:ObfyObfuscate",
            "-p:Configuration=Release",
            $"-p:TargetPath={targetDll}",
            $"-p:ObfyConfig={customConfig}",
            "-p:ObfyMapFile=artifacts/map.json",
            "-p:ObfyReportFile=artifacts/report.html",
            "-p:ObfyIncremental=true",
            "-p:ObfyPreservePublic=true",
            "-p:ObfyDryRun=true",
            "-p:ObfyVerbose=true",
            "-p:ObfyExtraArgs=--watermark-id ci-test",
            "-p:ObfyCli=echo OBFY_CMD:");
        exit3.ShouldBe(0, out3);
        var cmd3 = ExtractEchoedCommand(out3).Replace("\"", "");
        cmd3.ShouldContain($"-c {customConfig}");
        cmd3.ShouldNotContain("obfy.json");
        cmd3.ShouldNotContain(" -l ");
        cmd3.ShouldContain("--map artifacts/map.json");
        cmd3.ShouldContain("--report artifacts/report.html");
        cmd3.ShouldContain("--incremental");
        cmd3.ShouldContain("--preserve-public");
        cmd3.ShouldContain("--dry-run");
        cmd3.ShouldContain("--verbose");
        cmd3.ShouldContain("--no-logo");
        cmd3.ShouldContain("--watermark-id ci-test");
    }

    [Theory]
    [InlineData("-p:DesignTimeBuild=true")]
    [InlineData("-p:IsCrossTargetingBuild=true")]
    [InlineData("-p:ObfyEnabled=false")]
    public void ObfyObfuscateTarget_IsSkippedWhenGuarded(string guardProperty)
    {
        var harness = CreateHarnessProject(importTargets: true);
        var targetDll = Path.Combine(_tempDir, "out", "Sample.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(targetDll)!);
        File.WriteAllText(targetDll, "dummy");

        var (exitCode, output) = MsBuildEvaluation.Run(
            _tempDir,
            harness,
            "-t:ObfyObfuscate",
            "-p:Configuration=Release",
            $"-p:TargetPath={targetDll}",
            guardProperty,
            "-p:ObfyCli=echo OBFY_CMD:");

        exitCode.ShouldBe(0, output);
        output.ShouldNotContain("OBFY_CMD:");
    }

    private string CreateHarnessProject(bool importTargets)
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, importTargets ? "targets-harness.proj" : "props-harness.proj");
        var targetsImport = importTargets
            ? $"  <Import Project=\"{BuildTargetsPath}\" />\n"
            : string.Empty;

        File.WriteAllText(
            path,
            $"""
            <Project>
              <Import Project="{BuildPropsPath}" />
            {targetsImport}</Project>
            """);
        return path;
    }

    private static string ExtractEchoedCommand(string msbuildOutput)
    {
        var line = msbuildOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => l.Contains("OBFY_CMD:", StringComparison.Ordinal));
        line.ShouldNotBeNull($"Expected echoed command in MSBuild output:\n{msbuildOutput}");
        return line;
    }

    private static string? GetProperty(XElement root, string name) =>
        root.Elements("PropertyGroup").Elements(name).LastOrDefault()?.Value.Trim();

    private static string ReadVersionJson()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "version.json")));
        var root = document.RootElement;
        return $"{root.GetProperty("major").GetInt32()}.{root.GetProperty("minor").GetInt32()}.{root.GetProperty("patch").GetInt32()}";
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Obfy.sln")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not locate Obfy.sln from {AppContext.BaseDirectory}");
    }
}
