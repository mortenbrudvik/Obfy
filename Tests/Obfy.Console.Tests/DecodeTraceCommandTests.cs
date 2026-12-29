using System.CommandLine;
using System.Text.Json;
using Obfy.Console;
using Shouldly;

namespace Obfy.Console.Tests;

public sealed class DecodeTraceCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obfy-cli-decode-" + Guid.NewGuid().ToString("N"));

    public DecodeTraceCommandTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        CliDecodeTraceHandler.ReadInputOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task DecodeTrace_TextAndJsonFormats_AndOutputFile_WorkEndToEnd()
    {
        var mapPath = Path.Combine(_dir, "symbols.json");
        var tracePath = Path.Combine(_dir, "trace.txt");
        var outPath = Path.Combine(_dir, "decoded.json");

        var map = new Dictionary<string, string>
        {
            ["Namespace:MyApp.Services"] = "a",
            ["Type:MyApp.Services.AuthService"] = "A",
            ["Method:MyApp.Services.AuthService.VerifyToken(System.Boolean (System.String))"] = "m0"
        };
        await File.WriteAllTextAsync(mapPath, JsonSerializer.Serialize(map));
        await File.WriteAllTextAsync(tracePath, "System.UnauthorizedAccessException: denied\n   at a.A.m0(String token)\n");

        // Text output to stdout
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cmd = Program.CreateRootCommand();
        var config = new InvocationConfiguration { Output = stdout, Error = stderr };

        var rc1 = await cmd.Parse(["decode-trace", "--map", mapPath, "--input", tracePath]).InvokeAsync(config);
        rc1.ShouldBe(0, stderr.ToString());
        stdout.ToString().ShouldContain("at MyApp.Services.AuthService.VerifyToken(String token)");

        // JSON output to --output file
        var rc2 = await cmd.Parse(["decode-trace", "-m", mapPath, "-i", tracePath, "-f", "json", "-o", outPath]).InvokeAsync(config);
        rc2.ShouldBe(0, stderr.ToString());
        File.Exists(outPath).ShouldBeTrue();
        var json = await File.ReadAllTextAsync(outPath);
        json.ShouldContain("\"resolvedFrames\": 1");
        json.ShouldContain("MyApp.Services.AuthService.VerifyToken");
    }

    [Fact]
    public async Task DecodeTrace_ReadsFromStdinSeam_AndRejectsMissingMapOrBadFormat()
    {
        var mapPath = Path.Combine(_dir, "symbols.json");
        await File.WriteAllTextAsync(mapPath, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["Type:Demo.Worker"] = "W",
            ["Method:Demo.Worker.Run(System.Void ())"] = "r"
        }));

        CliDecodeTraceHandler.ReadInputOverride = _ => Task.FromResult("   at Demo.W.r()");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cmd = Program.CreateRootCommand();
        var config = new InvocationConfiguration { Output = stdout, Error = stderr };

        var ok = await cmd.Parse(["decode-trace", "--map", mapPath]).InvokeAsync(config);
        ok.ShouldBe(0, stderr.ToString());
        stdout.ToString().ShouldContain("at Demo.Worker.Run()");

        var missingMap = await cmd.Parse(["decode-trace"]).InvokeAsync(config);
        missingMap.ShouldBe(1);
        stderr.ToString().ShouldContain("--map");

        var badFmt = await cmd.Parse(["decode-trace", "--map", mapPath, "--format", "xml"]).InvokeAsync(config);
        badFmt.ShouldBe(1);
        stderr.ToString().ShouldContain("Unknown format");
    }

    [Fact]
    public async Task PrivatePdbCliOption_EnablesEmitPrivatePdbAndSetsDirectory()
    {
        var pdbDir = new DirectoryInfo(Path.Combine(_dir, "pdbs"));
        var settings = await CliSettingsLoader.BuildSettingsAsync(
            configFile: null,
            level: "standard",
            stringEncrypt: false,
            controlFlow: false,
            rename: false,
            antiDebug: false,
            stripMetadata: false,
            encryptResources: false,
            preservePublic: false,
            privatePdbDirectory: pdbDir);

        settings.Metadata.EmitPrivatePdb.ShouldBeTrue();
        settings.Metadata.PrivatePdbDirectory.ShouldBe(pdbDir.FullName);
    }
}
