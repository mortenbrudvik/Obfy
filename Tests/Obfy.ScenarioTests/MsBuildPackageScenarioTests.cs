using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using dnlib.DotNet;
using Shouldly;

namespace Obfy.ScenarioTests;

public class MsBuildPackageScenarioTests
{
    private const string SecretLiteral = "obfy-msbuild-package-secret-98765";

    [Fact]
    public void PackageReference_ObfuscatesReleaseBuildsAndSkipsDebugOrDisabledBuilds()
    {
        var repo = ScenarioHarness.FindRepoRoot();
        var version = ReadVersionJson(repo);
        var tempRoot = Path.Combine(Path.GetTempPath(), "obfy-msbuild-pkg-" + Guid.NewGuid().ToString("N"));
        var feedDir = Path.Combine(tempRoot, "feed");
        var packagesDir = Path.Combine(tempRoot, "packages");
        var appDir = Path.Combine(tempRoot, "SampleApp");

        Directory.CreateDirectory(feedDir);
        Directory.CreateDirectory(packagesDir);
        Directory.CreateDirectory(appDir);

        try
        {
            // 1. Pack Obfy.MSBuild into an isolated local NuGet feed and inspect the .nupkg structure.
            var msbuildProj = Path.Combine(repo, "Src", "Obfy.MSBuild", "Obfy.MSBuild.csproj");
            var packResult = ScenarioHarness.RunProcess(
                "dotnet",
                $"pack \"{msbuildProj}\" -c Release -p:SkipFrontendBuild=true -p:UseSharedCompilation=false -o \"{feedDir}\" --nologo",
                repo,
                ScenarioHarness.DefaultBuildTimeoutMs);
            packResult.ExitCode.ShouldBe(0, packResult.StdOut + Environment.NewLine + packResult.StdErr);

            var nupkgPath = Path.Combine(feedDir, $"Obfy.MSBuild.{version}.nupkg");
            File.Exists(nupkgPath).ShouldBeTrue($"Expected packed NuGet package at {nupkgPath}");

            VerifyNupkgContents(nupkgPath);

            // 2. Create a standalone temp SDK console app referencing Obfy.MSBuild from the local feed.
            var repoGlobalJson = Path.Combine(repo, "global.json");
            if (File.Exists(repoGlobalJson))
                File.Copy(repoGlobalJson, Path.Combine(appDir, "global.json"));

            File.WriteAllText(
                Path.Combine(appDir, "nuget.config"),
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <config>
                    <add key="globalPackagesFolder" value="{packagesDir}" />
                  </config>
                  <packageSources>
                    <clear />
                    <add key="local-obfy" value="{feedDir}" />
                  </packageSources>
                </configuration>
                """);

            var mapPath = Path.Combine(appDir, "artifacts", "obfy-map.json");
            var reportPath = Path.Combine(appDir, "artifacts", "obfy-report.html");
            var appCsproj = Path.Combine(appDir, "SampleApp.csproj");

            File.WriteAllText(
                appCsproj,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <ObfyMapFile>{mapPath}</ObfyMapFile>
                    <ObfyReportFile>{reportPath}</ObfyReportFile>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Obfy.MSBuild" Version="{version}" PrivateAssets="all" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(
                Path.Combine(appDir, "Program.cs"),
                $$"""
                using System;

                namespace SampleApp;

                internal static class SecretWorker
                {
                    private static string GetSecretToken() => "{{SecretLiteral}}";

                    internal static string BuildGreeting(string target)
                    {
                        var token = GetSecretToken();
                        var code = target.Length * 7 + token.Length;
                        return $"OK:{target}:{token}:{code}";
                    }
                }

                internal static class Program
                {
                    public static int Main()
                    {
                        Console.WriteLine(SecretWorker.BuildGreeting("msbuild"));
                        return 0;
                    }
                }
                """);

            var expectedOutput = $"OK:msbuild:{SecretLiteral}:{"msbuild".Length * 7 + SecretLiteral.Length}";

            // 3. Debug build: ObfyEnabled defaults to false -> NOT obfuscated, runs normally.
            ScenarioHarness.DotnetBuild(appCsproj, configuration: "Debug");

            var debugDll = Path.Combine(appDir, "bin", "Debug", "net10.0", "SampleApp.dll");
            File.Exists(debugDll).ShouldBeTrue(debugDll);
            var debugBytes = File.ReadAllBytes(debugDll);
            ContainsLiteral(debugBytes, SecretLiteral).ShouldBeTrue("Debug build should not encrypt string literals");
            HasType(debugBytes, "SecretWorker").ShouldBeTrue("Debug build should not rename types");
            File.Exists(mapPath).ShouldBeFalse("Debug build should not generate a symbol map");
            File.Exists(reportPath).ShouldBeFalse("Debug build should not generate an obfuscation report");

            var debugRun = ScenarioHarness.RunDotnet(debugDll);
            debugRun.ExitCode.ShouldBe(0, debugRun.StdOut + Environment.NewLine + debugRun.StdErr);
            debugRun.StdOut.Trim().ShouldBe(expectedOutput);

            // 4. Release build: ObfyObfuscate runs automatically -> renames SecretWorker, encrypts secret, writes map & report, still runs!
            ScenarioHarness.DotnetBuild(appCsproj, configuration: "Release");

            var releaseDll = Path.Combine(appDir, "bin", "Release", "net10.0", "SampleApp.dll");
            File.Exists(releaseDll).ShouldBeTrue(releaseDll);
            var releaseBytes = File.ReadAllBytes(releaseDll);
            ContainsLiteral(releaseBytes, SecretLiteral).ShouldBeFalse("Release build should encrypt plaintext secret literals");
            HasType(releaseBytes, "SecretWorker").ShouldBeFalse("Release build should rename SecretWorker");

            File.Exists(mapPath).ShouldBeTrue($"Expected map file at {mapPath}");
            File.ReadAllText(mapPath).ShouldContain("SecretWorker");
            File.Exists(reportPath).ShouldBeTrue($"Expected report file at {reportPath}");
            File.ReadAllText(reportPath).ShouldContain("<html");

            var releaseRun = ScenarioHarness.RunDotnet(releaseDll);
            releaseRun.ExitCode.ShouldBe(0, releaseRun.StdOut + Environment.NewLine + releaseRun.StdErr);
            releaseRun.StdOut.Trim().ShouldBe(expectedOutput);

            // 5. Release build with -p:ObfyEnabled=false: skips obfuscation cleanly.
            ScenarioHarness.DotnetBuild(appCsproj, configuration: "Release", extraArgs: "-t:Rebuild -p:ObfyEnabled=false");

            var disabledBytes = File.ReadAllBytes(releaseDll);
            ContainsLiteral(disabledBytes, SecretLiteral).ShouldBeTrue("ObfyEnabled=false should skip string encryption");
            HasType(disabledBytes, "SecretWorker").ShouldBeTrue("ObfyEnabled=false should skip symbol renaming");

            var disabledRun = ScenarioHarness.RunDotnet(releaseDll);
            disabledRun.ExitCode.ShouldBe(0, disabledRun.StdOut + Environment.NewLine + disabledRun.StdErr);
            disabledRun.StdOut.Trim().ShouldBe(expectedOutput);
        }
        finally
        {
            ScenarioHarness.TryDelete(tempRoot);
        }
    }

    private static void VerifyNupkgContents(string nupkgPath)
    {
        using var zip = ZipFile.OpenRead(nupkgPath);
        var entries = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        entries.ShouldContain("build/Obfy.MSBuild.props");
        entries.ShouldContain("build/Obfy.MSBuild.targets");
        entries.ShouldContain("buildTransitive/Obfy.MSBuild.props");
        entries.ShouldContain("buildTransitive/Obfy.MSBuild.targets");
        entries.ShouldContain("README.md");
        entries.ShouldContain("tools/net10.0/obfy.dll");
        entries.ShouldContain("tools/net10.0/obfy.deps.json");
        entries.ShouldContain("tools/net10.0/obfy.runtimeconfig.json");
        entries.ShouldContain("tools/net10.0/Obfy.Core.dll");
        entries.ShouldContain("tools/net10.0/dnlib.dll");

        entries.ShouldNotContain(e => e.StartsWith("lib/", StringComparison.OrdinalIgnoreCase));
        entries.ShouldNotContain(e => e.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        entries.ShouldNotContain(e => e.Contains("/publish/", StringComparison.OrdinalIgnoreCase));

        var nuspecEntry = zip.GetEntry("Obfy.MSBuild.nuspec");
        nuspecEntry.ShouldNotBeNull();
        using var stream = nuspecEntry!.Open();
        var nuspec = XDocument.Load(stream);
        var ns = nuspec.Root!.GetDefaultNamespace();
        nuspec.Descendants(ns + "developmentDependency").SingleOrDefault()?.Value.ShouldBe("true");
    }

    private static bool ContainsLiteral(byte[] assemblyBytes, string value) =>
        Encoding.Unicode.GetString(assemblyBytes).Contains(value, StringComparison.Ordinal) ||
        Encoding.ASCII.GetString(assemblyBytes).Contains(value, StringComparison.Ordinal);

    private static bool HasType(byte[] assemblyBytes, string typeName)
    {
        using var module = ModuleDefMD.Load(assemblyBytes);
        return module.Types.Any(t => t.Name == typeName);
    }

    private static string ReadVersionJson(string repoRoot)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "version.json")));
        var root = document.RootElement;
        return $"{root.GetProperty("major").GetInt32()}.{root.GetProperty("minor").GetInt32()}.{root.GetProperty("patch").GetInt32()}";
    }
}
