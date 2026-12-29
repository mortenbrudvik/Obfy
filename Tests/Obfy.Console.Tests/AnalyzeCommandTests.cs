using System.CommandLine;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Console;
using Shouldly;

namespace Obfy.Console.Tests;

public sealed class AnalyzeCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-cli-analyze-" + Guid.NewGuid().ToString("N"));

    public AnalyzeCommandTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task AnalyzeSubcommand_AndRootAnalyzeFlag_OutputTextAndJsonReports()
    {
        const string source = """
            using System;
            namespace SampleCli
            {
                public sealed class LoadedByName { }
                public static class Entry
                {
                    public static Type? Find() => Type.GetType("SampleCli.LoadedByName");
                }
            }
            """;

        var dllPath = CompileSample(source, "SampleCli.dll");
        var jsonOut = Path.Combine(_dir, "analysis.json");

        var cmd = Program.CreateRootCommand();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var config = new InvocationConfiguration { Output = stdout, Error = stderr };

        // 1. Subcommand text output
        var rcText = await cmd.Parse(["analyze", dllPath]).InvokeAsync(config);
        rcText.ShouldBe(0, stderr.ToString());
        stdout.ToString().ShouldContain("SampleCli.dll");
        stdout.ToString().ShouldContain("DynamicTypeLookup");
        stdout.ToString().ShouldContain("SampleCli.LoadedByName");

        // 2. Subcommand JSON output to file
        var rcJson = await cmd.Parse(["analyze", dllPath, "--format", "json", "--output", jsonOut]).InvokeAsync(config);
        rcJson.ShouldBe(0, stderr.ToString());
        File.Exists(jsonOut).ShouldBeTrue();
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonOut));
        doc.RootElement.GetProperty("summary").GetProperty("highRisks").GetInt32().ShouldBeGreaterThanOrEqualTo(1);

        // 3. Root --analyze flag works without creating an obfuscated DLL
        var stdout2 = new StringWriter();
        var rcFlag = await cmd.Parse([dllPath, "--analyze", "--no-logo"]).InvokeAsync(
            new InvocationConfiguration { Output = stdout2, Error = stderr });
        rcFlag.ShouldBe(0, stderr.ToString());
        stdout2.ToString().ShouldContain("DynamicTypeLookup");
        File.Exists(Path.Combine(_dir, "SampleCli.obfuscated.dll")).ShouldBeFalse();
    }

    private string CompileSample(string source, string fileName)
    {
        var outPath = Path.Combine(_dir, fileName);
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll"))
        };
        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(fileName),
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emit = compilation.Emit(outPath);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics));
        return outPath;
    }
}
