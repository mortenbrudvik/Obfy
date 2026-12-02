using System.Text;
using System.Text.Json;
using dnlib.DotNet;
using Shouldly;

namespace Obfy.Console.Tests;

/// <summary>
/// Pins the documented MSBuild post-build step (<c>README.md</c>, <c>docs/Advanced.md</c>,
/// <c>examples/MsBuildIntegration</c>): <c>obfy $(TargetPath) -c obfy.json -o $(TargetDir)</c> writes the result over
/// the build output it just read. Refusing "output equals input" (review item) would break that workflow, so a change
/// that does must also change the docs, the example and <c>MsBuildIntegrationTests</c>, and decide this test.
/// </summary>
public class CliInPlaceOutputTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ObfyInPlace_{Guid.NewGuid():N}");

    public CliInPlaceOutputTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task SingleFile_OutputFolderIsTheInputFolder_ReplacesTheInputInPlace()
    {
        var input = ConsoleTestAssembly.Create(_root, "App.dll", typeName: "KeepOrRename");
        var before = File.ReadAllBytes(input);

        using var capture = new AnsiConsoleCapture();
        var exitCode = await CommandLineTestHelpers.InvokeAsync(
            Program.CreateRootCommand(), $"\"{input}\" -o \"{_root}\" -l minimal --no-logo");

        exitCode.ShouldBe(0, capture.Text);
        File.ReadAllBytes(input).ShouldNotBe(before, "the output replaces the input");
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));
        module.Types.ShouldNotContain(t => t.Name == "KeepOrRename");
        Directory.GetFiles(_root).Select(Path.GetFileName).ShouldBe(["App.dll"], "no stray temp or sibling files");
    }

    [Fact]
    public async Task Merge_OutputFolderIsPrimaryInputFolder_ReplacesPrimaryAtomicallyAndLeavesNoTempFiles()
    {
        var primary = ConsoleTestAssembly.Create(_root, "Primary.dll", typeName: "PrimaryType");
        var secondary = ConsoleTestAssembly.Create(_root, "Secondary.dll", typeName: "SecondaryType");
        var beforePrimary = File.ReadAllBytes(primary);
        var beforeSecondary = File.ReadAllBytes(secondary);

        using var capture = new AnsiConsoleCapture();
        var exitCode = await CommandLineTestHelpers.InvokeAsync(
            Program.CreateRootCommand(), $"\"{primary}\" \"{secondary}\" --merge -o \"{_root}\" -l minimal --no-logo");

        exitCode.ShouldBe(0, capture.Text);
        var afterPrimary = File.ReadAllBytes(primary);
        afterPrimary.ShouldNotBe(beforePrimary, "the merged output replaces the primary input");
        File.ReadAllBytes(secondary).ShouldBe(beforeSecondary, "merge leaves secondary input untouched");

        using var module = ModuleDefMD.Load(afterPrimary);
        module.Types.ShouldNotContain(t => t.Name == "PrimaryType");
        module.Types.ShouldNotContain(t => t.Name == "SecondaryType");
        module.Types.Count(t => !t.IsGlobalModuleType).ShouldBe(2, "merged assembly holds types from both inputs");

        Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories).ShouldBeEmpty();
        Directory.GetFiles(_root).Select(Path.GetFileName).OrderBy(static n => n, StringComparer.Ordinal)
            .ShouldBe(["Primary.dll", "Secondary.dll"], ignoreOrder: false, customMessage: "no stray temp or sibling files");
    }

    [Fact]
    public async Task LooseClosedSet_TwoDlls_OutputFolderIsInputsFolder_ReplacesBothInPlaceAndLeavesNoTempFiles()
    {
        var alpha = ConsoleTestAssembly.Create(_root, "Alpha.dll", typeName: "AlphaType");
        var beta = ConsoleTestAssembly.Create(_root, "Beta.dll", typeName: "BetaType");
        var beforeAlpha = File.ReadAllBytes(alpha);
        var beforeBeta = File.ReadAllBytes(beta);

        using var capture = new AnsiConsoleCapture();
        var exitCode = await CommandLineTestHelpers.InvokeAsync(
            Program.CreateRootCommand(), $"\"{alpha}\" \"{beta}\" -o \"{_root}\" -l standard --no-logo");

        exitCode.ShouldBe(0, capture.Text);
        var afterAlpha = File.ReadAllBytes(alpha);
        var afterBeta = File.ReadAllBytes(beta);
        afterAlpha.ShouldNotBe(beforeAlpha, "Alpha.dll should be replaced in-place");
        afterBeta.ShouldNotBe(beforeBeta, "Beta.dll should be replaced in-place");
        afterAlpha.AsSpan().IndexOf(Encoding.Unicode.GetBytes("Hello, World!")).ShouldBe(-1);
        afterBeta.AsSpan().IndexOf(Encoding.Unicode.GetBytes("Hello, World!")).ShouldBe(-1);

        using (var alphaModule = ModuleDefMD.Load(afterAlpha))
            alphaModule.Types.Count.ShouldBeGreaterThan(0);
        using (var betaModule = ModuleDefMD.Load(afterBeta))
            betaModule.Types.Count.ShouldBeGreaterThan(0);

        Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories).ShouldBeEmpty();
        Directory.GetFiles(_root).Select(Path.GetFileName).OrderBy(static n => n, StringComparer.Ordinal)
            .ShouldBe(["Alpha.dll", "Beta.dll"], ignoreOrder: false, customMessage: "no stray temp or backup files");
    }

    [Fact]
    public async Task FailedInPlaceRun_MissingSigningKey_PreservesOriginalBytesAndLeavesNoTempFiles()
    {
        var appDir = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var cfgDir = Directory.CreateDirectory(Path.Combine(_root, "cfg")).FullName;
        var input = ConsoleTestAssembly.Create(appDir, "App.dll", typeName: "OriginalType");
        var before = File.ReadAllBytes(input);

        var configPath = Path.Combine(cfgDir, "obfy.json");
        var missingKey = Path.Combine(cfgDir, "missing.snk");
        File.WriteAllText(
            configPath,
            JsonSerializer.Serialize(new
            {
                level = "minimal",
                signing = new
                {
                    enabled = true,
                    keyFile = missingKey
                }
            }));

        using var capture = new AnsiConsoleCapture();
        var exitCode = await CommandLineTestHelpers.InvokeAsync(
            Program.CreateRootCommand(), $"\"{input}\" -c \"{configPath}\" -o \"{appDir}\" --no-logo");

        exitCode.ShouldNotBe(0, capture.Text);
        capture.Text.ShouldContain("Signing key file not found");
        File.ReadAllBytes(input).ShouldBe(before, "a failed in-place run must preserve the original input bytes");
        Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories).ShouldBeEmpty();
        Directory.GetFiles(appDir).Select(Path.GetFileName).ShouldBe(["App.dll"], "no stray temp or backup files");
    }
}
