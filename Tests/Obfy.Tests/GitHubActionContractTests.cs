using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;

namespace Obfy.Tests;

public class GitHubActionContractTests : IDisposable
{
    private static readonly string[] ExpectedInputs =
    [
        "input",
        "output",
        "config",
        "level",
        "analyze",
        "closed-set",
        "reproducible",
        "seed",
        "map",
        "report",
        "obfy-version",
        "cli-path",
        "working-directory",
        "extra-args"
    ];

    private static readonly string[] ExpectedOutputs =
    [
        "exit-code",
        "map-path",
        "report-path"
    ];

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"obfy-action-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratch))
                Directory.Delete(_scratch, recursive: true);
        }
        catch
        {
            // Ignore cleanup race on locked temp files.
        }
    }

    [Fact]
    public void ActionYml_HasExpectedMetadataBrandingAndCompositeRunner()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());

        action.TopLevelScalars["name"].ShouldBe("Obfy .NET Obfuscator");
        action.TopLevelScalars["description"].ShouldNotBeNullOrWhiteSpace();
        action.TopLevelScalars["author"].ShouldBe("Obfy Contributors");
        action.Branding["icon"].ShouldBe("shield");
        action.Branding["color"].ShouldBe("blue");
        action.RunsUsing.ShouldBe("composite");
        action.StepId.ShouldNotBeNullOrWhiteSpace();
        action.StepShell.ShouldBe("pwsh");
    }

    [Fact]
    public void ActionYml_DeclaresAllExpectedInputsWithRequiredFlagsAndDefaults()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());

        action.Inputs.Keys.Order(StringComparer.Ordinal).ShouldBe(ExpectedInputs.Order(StringComparer.Ordinal));

        foreach (var (name, spec) in action.Inputs)
        {
            spec.ShouldContainKey("description", $"Input '{name}' must have a description");
            spec["description"].ShouldNotBeNullOrWhiteSpace($"Input '{name}' description must not be empty");
            spec.ShouldContainKey("required", $"Input '{name}' must declare 'required'");
        }

        action.Inputs["input"]["required"].ShouldBe("true");
        foreach (var optional in ExpectedInputs.Where(static name => name != "input"))
        {
            action.Inputs[optional]["required"].ShouldBe("false", $"Input '{optional}' should be optional");
        }

        action.Inputs["analyze"]["default"].ShouldBe("false");
        action.Inputs["closed-set"]["default"].ShouldBe("false");
        action.Inputs["reproducible"]["default"].ShouldBe("false");
        action.Inputs["obfy-version"]["default"].ShouldBe("latest");
        action.Inputs["working-directory"]["default"].ShouldBe(".");
    }

    [Fact]
    public void ActionYml_DeclaresAllExpectedOutputsWiredToCompositeStep()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());

        action.Outputs.Keys.Order(StringComparer.Ordinal).ShouldBe(ExpectedOutputs.Order(StringComparer.Ordinal));

        foreach (var name in ExpectedOutputs)
        {
            var spec = action.Outputs[name];
            spec.ShouldContainKey("description", $"Output '{name}' must have a description");
            spec["description"].ShouldNotBeNullOrWhiteSpace();
            spec.ShouldContainKey("value", $"Output '{name}' must bind a step output value");
            spec["value"].ShouldBe($"${{{{ steps.{action.StepId}.outputs.{name} }}}}");
        }
    }

    [Fact]
    public void ActionYml_RunScriptReadsEnvVars_AndPreventsExpressionInjection()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());
        var script = action.RunScript;

        script.ShouldNotBeNullOrWhiteSpace();

        // Security contract: never interpolate ${{ ... }} directly into executable shell code.
        script.ShouldNotContain("${{", Case.Insensitive, "run script must read $env:INPUT_* instead of raw ${{ ... }} interpolation");
        Regex.IsMatch(script, @"\b(Invoke-Expression|iex)\b", RegexOptions.IgnoreCase)
            .ShouldBeFalse("run script must not use Invoke-Expression / iex");

        foreach (var inputName in ExpectedInputs)
        {
            var envVar = "INPUT_" + inputName.Replace('-', '_').ToUpperInvariant();
            action.StepEnv.ShouldContainKey(envVar, $"Step env must map input '{inputName}' to '{envVar}'");
            action.StepEnv[envVar].ShouldBe($"${{{{ inputs.{inputName} }}}}");
            script.ShouldContain($"$env:{envVar}", Case.Sensitive, $"run script must consume '$env:{envVar}'");
        }

        script.ShouldContain("$env:GITHUB_OUTPUT");
        script.ShouldContain("$env:GITHUB_STEP_SUMMARY");
    }

    [Fact]
    public void DocsGitHubAction_DocumentsEveryDeclaredInputOutputAndCoreWorkflow()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());
        var docPath = Path.Combine(RepoRoot(), "docs", "GitHub-Action.md");
        File.Exists(docPath).ShouldBeTrue($"Expected documentation file at {docPath}");

        var markdown = File.ReadAllText(docPath);

        foreach (var inputName in action.Inputs.Keys)
        {
            markdown.ShouldContain($"`{inputName}`", Case.Sensitive,
                $"docs/GitHub-Action.md must document input '{inputName}'");
        }

        foreach (var outputName in action.Outputs.Keys)
        {
            markdown.ShouldContain($"`{outputName}`", Case.Sensitive,
                $"docs/GitHub-Action.md must document output '{outputName}'");
        }

        markdown.ShouldContain("reproducible", Case.Insensitive);
        markdown.ShouldContain("upload-artifact", Case.Insensitive);
        markdown.ShouldContain("analyze", Case.Insensitive);
        markdown.ShouldContain("closed-set", Case.Insensitive);
    }

    [Fact]
    public void ActionYml_RunScript_HasValidPowerShellSyntax()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());
        Directory.CreateDirectory(_scratch);
        var scriptPath = Path.Combine(_scratch, "action-run.ps1");
        File.WriteAllText(scriptPath, action.RunScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var checker = """
            param([string]$Path)
            $tokens = $null
            $errors = $null
            [void][System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
            if ($errors -and $errors.Count -gt 0) {
                foreach ($err in $errors) {
                    [Console]::Error.WriteLine($err.ToString())
                }
                exit 1
            }
            exit 0
            """;
        var checkerPath = Path.Combine(_scratch, "check-syntax.ps1");
        File.WriteAllText(checkerPath, checker, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var (exitCode, _, stderr) = RunPwsh(["-NoProfile", "-File", checkerPath, "-Path", scriptPath]);
        exitCode.ShouldBe(0, $"action.yml pwsh script has syntax errors:{Environment.NewLine}{stderr}");
    }

    [Fact]
    public void ActionYml_RunScript_BuildsArgsWritesOutputsAndRedactsSeedInSummary()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());
        Directory.CreateDirectory(_scratch);

        var scriptPath = Path.Combine(_scratch, "action-run.ps1");
        File.WriteAllText(scriptPath, action.RunScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var workDir = Path.Combine(_scratch, "workspace");
        Directory.CreateDirectory(workDir);
        var spacedFile = Path.Combine(workDir, "My App.dll");
        File.WriteAllText(spacedFile, "placeholder");

        var capturedArgsPath = Path.Combine(_scratch, "captured-args.json");
        var mockCliPath = Path.Combine(_scratch, "mock-obfy.ps1");
        File.WriteAllText(mockCliPath, $$"""
            if ($args.Count -eq 1 -and $args[0] -eq '--help') {
                Write-Output 'Usage: obfy <input> [options]'
                Write-Output '  --closed-set  Enable closed-set mode'
                exit 0
            }
            $json = ConvertTo-Json -InputObject @($args) -Compress
            [System.IO.File]::WriteAllText('{{capturedArgsPath.Replace("'", "''")}}', $json, [System.Text.UTF8Encoding]::new($false))
            for ($i = 0; $i -lt $args.Count; $i++) {
                if (($args[$i] -eq '--map' -or $args[$i] -eq '--report') -and ($i + 1) -lt $args.Count) {
                    $target = [System.IO.Path]::GetFullPath($args[$i + 1], (Get-Location).Path)
                    $parent = [System.IO.Path]::GetDirectoryName($target)
                    if ($parent) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
                    [System.IO.File]::WriteAllText($target, '{}', [System.Text.UTF8Encoding]::new($false))
                }
            }
            exit 0
            """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var githubOutput = Path.Combine(_scratch, "github-output.txt");
        var githubSummary = Path.Combine(_scratch, "github-summary.md");
        const string secretSeed = "top-secret-build-seed-999";

        var env = new Dictionary<string, string?>
        {
            ["INPUT_INPUT"] = "My App.dll\nLib.dll",
            ["INPUT_OUTPUT"] = "dist",
            ["INPUT_CONFIG"] = "obfy.json",
            ["INPUT_LEVEL"] = "Maximum",
            ["INPUT_ANALYZE"] = "false",
            ["INPUT_CLOSED_SET"] = "true",
            ["INPUT_REPRODUCIBLE"] = "true",
            ["INPUT_SEED"] = secretSeed,
            ["INPUT_MAP"] = "artifacts/symbols.json",
            ["INPUT_REPORT"] = "artifacts/report.json",
            ["INPUT_OBFY_VERSION"] = "latest",
            ["INPUT_CLI_PATH"] = mockCliPath,
            ["INPUT_WORKING_DIRECTORY"] = workDir,
            ["INPUT_EXTRA_ARGS"] = "--verbose --watermark-id \"build 42\"",
            ["GITHUB_OUTPUT"] = githubOutput,
            ["GITHUB_STEP_SUMMARY"] = githubSummary
        };

        var (exitCode, stdout, stderr) = RunPwsh(["-NoProfile", "-File", scriptPath], env);
        exitCode.ShouldBe(0, $"stdout:{Environment.NewLine}{stdout}{Environment.NewLine}stderr:{Environment.NewLine}{stderr}");

        var capturedArgs = JsonSerializer.Deserialize<string[]>(File.ReadAllText(capturedArgsPath));
        capturedArgs.ShouldBe(
        [
            "My App.dll",
            "Lib.dll",
            "--output", "dist",
            "--config", "obfy.json",
            "--level", "aggressive",
            "--closed-set",
            "--reproducible",
            "--seed", secretSeed,
            "--map", "artifacts/symbols.json",
            "--report", "artifacts/report.json",
            "--verbose",
            "--watermark-id", "build 42"
        ]);

        var outputLines = File.ReadAllLines(githubOutput);
        outputLines.ShouldContain("exit-code=0");
        outputLines.ShouldContain($"map-path={Path.Combine(workDir, "artifacts", "symbols.json")}");
        outputLines.ShouldContain($"report-path={Path.Combine(workDir, "artifacts", "report.json")}");

        var summary = File.ReadAllText(githubSummary);
        summary.ShouldContain("### Obfy Summary");
        summary.ShouldContain("Succeeded");
        summary.ShouldNotContain(secretSeed, Case.Insensitive, "step summary must not leak secret seed values");
    }

    [Fact]
    public void ActionYml_RunScript_AnalyzeModeInvokesAnalyzeSubcommandWithJsonFormat()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());
        Directory.CreateDirectory(_scratch);

        var scriptPath = Path.Combine(_scratch, "action-run.ps1");
        File.WriteAllText(scriptPath, action.RunScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var workDir = Path.Combine(_scratch, "analyze-ws");
        Directory.CreateDirectory(workDir);

        var capturedArgsPath = Path.Combine(_scratch, "analyze-args.json");
        var mockCliPath = Path.Combine(_scratch, "mock-obfy-analyze.ps1");
        File.WriteAllText(mockCliPath, $$$"""
            $json = ConvertTo-Json -InputObject @($args) -Compress
            [System.IO.File]::WriteAllText('{{{capturedArgsPath.Replace("'", "''")}}}', $json, [System.Text.UTF8Encoding]::new($false))
            for ($i = 0; $i -lt $args.Count; $i++) {
                if ($args[$i] -eq '--output' -and ($i + 1) -lt $args.Count) {
                    $target = [System.IO.Path]::GetFullPath($args[$i + 1], (Get-Location).Path)
                    $parent = [System.IO.Path]::GetDirectoryName($target)
                    if ($parent) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
                    [System.IO.File]::WriteAllText($target, '{"summary":{}}', [System.Text.UTF8Encoding]::new($false))
                }
            }
            exit 0
            """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var githubOutput = Path.Combine(_scratch, "analyze-output.txt");
        var env = new Dictionary<string, string?>
        {
            ["INPUT_INPUT"] = "MyApp.sln",
            ["INPUT_OUTPUT"] = "",
            ["INPUT_CONFIG"] = "obfy.json",
            ["INPUT_LEVEL"] = "Basic",
            ["INPUT_ANALYZE"] = "true",
            ["INPUT_CLOSED_SET"] = "false",
            ["INPUT_REPRODUCIBLE"] = "true",
            ["INPUT_SEED"] = "ignored-in-analyze",
            ["INPUT_MAP"] = "ignored.json",
            ["INPUT_REPORT"] = "out/risks.json",
            ["INPUT_OBFY_VERSION"] = "latest",
            ["INPUT_CLI_PATH"] = mockCliPath,
            ["INPUT_WORKING_DIRECTORY"] = workDir,
            ["INPUT_EXTRA_ARGS"] = "--preserve-public",
            ["GITHUB_OUTPUT"] = githubOutput,
            ["GITHUB_STEP_SUMMARY"] = ""
        };

        var (exitCode, stdout, stderr) = RunPwsh(["-NoProfile", "-File", scriptPath], env);
        exitCode.ShouldBe(0, $"stdout:{Environment.NewLine}{stdout}{Environment.NewLine}stderr:{Environment.NewLine}{stderr}");

        var capturedArgs = JsonSerializer.Deserialize<string[]>(File.ReadAllText(capturedArgsPath));
        capturedArgs.ShouldBe(
        [
            "analyze",
            "MyApp.sln",
            "--config", "obfy.json",
            "--level", "minimal",
            "--output", "out/risks.json",
            "--format", "json",
            "--preserve-public"
        ]);

        var outputLines = File.ReadAllLines(githubOutput);
        outputLines.ShouldContain("exit-code=0");
        outputLines.ShouldContain("map-path=");
        outputLines.ShouldContain($"report-path={Path.Combine(workDir, "out", "risks.json")}");
    }

    [Fact]
    public void ActionYml_RunScript_PropagatesNonZeroExitCodeAndDoesNotEvaluateShellMetacharacters()
    {
        var action = ParsedActionYml.Load(ActionYmlPath());
        Directory.CreateDirectory(_scratch);

        var scriptPath = Path.Combine(_scratch, "action-run.ps1");
        File.WriteAllText(scriptPath, action.RunScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var workDir = Path.Combine(_scratch, "fail-ws");
        Directory.CreateDirectory(workDir);

        var capturedArgsPath = Path.Combine(_scratch, "fail-args.json");
        var mockCliPath = Path.Combine(_scratch, "mock-obfy-fail.ps1");
        File.WriteAllText(mockCliPath, $$"""
            $json = ConvertTo-Json -InputObject @($args) -Compress
            [System.IO.File]::WriteAllText('{{capturedArgsPath.Replace("'", "''")}}', $json, [System.Text.UTF8Encoding]::new($false))
            exit 2
            """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var githubOutput = Path.Combine(_scratch, "fail-output.txt");
        var githubSummary = Path.Combine(_scratch, "fail-summary.md");
        const string trickySeed = "$(throw 'must-not-execute');&whoami";

        var env = new Dictionary<string, string?>
        {
            ["INPUT_INPUT"] = "App.dll",
            ["INPUT_ANALYZE"] = "false",
            ["INPUT_CLOSED_SET"] = "false",
            ["INPUT_REPRODUCIBLE"] = "false",
            ["INPUT_SEED"] = trickySeed,
            ["INPUT_CLI_PATH"] = mockCliPath,
            ["INPUT_WORKING_DIRECTORY"] = workDir,
            ["INPUT_EXTRA_ARGS"] = "--watermark-id '$(Write-Output pwned)'",
            ["GITHUB_OUTPUT"] = githubOutput,
            ["GITHUB_STEP_SUMMARY"] = githubSummary
        };

        var (exitCode, stdout, stderr) = RunPwsh(["-NoProfile", "-File", scriptPath], env);
        exitCode.ShouldBe(2, $"stdout:{Environment.NewLine}{stdout}{Environment.NewLine}stderr:{Environment.NewLine}{stderr}");

        var capturedArgs = JsonSerializer.Deserialize<string[]>(File.ReadAllText(capturedArgsPath));
        capturedArgs.ShouldBe(
        [
            "App.dll",
            "--seed", trickySeed,
            "--watermark-id", "$(Write-Output pwned)"
        ]);

        File.ReadAllLines(githubOutput).ShouldContain("exit-code=2");
        var summary = File.ReadAllText(githubSummary);
        summary.ShouldContain("Failed (exit code 2)");
        summary.ShouldNotContain(trickySeed);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunPwsh(
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var start = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                if (value is null)
                    start.Environment.Remove(key);
                else
                    start.Environment[key] = value;
            }
        }

        using var process = Process.Start(start);
        process.ShouldNotBeNull();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private static string ActionYmlPath() => Path.Combine(RepoRoot(), "action.yml");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Obfy.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }

    private sealed class ParsedActionYml
    {
        public Dictionary<string, string> TopLevelScalars { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Branding { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Inputs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Outputs { get; } = new(StringComparer.Ordinal);
        public string RunsUsing { get; private set; } = string.Empty;
        public string StepId { get; private set; } = string.Empty;
        public string StepShell { get; private set; } = string.Empty;
        public Dictionary<string, string> StepEnv { get; } = new(StringComparer.Ordinal);
        public string RunScript { get; private set; } = string.Empty;

        public static ParsedActionYml Load(string path)
        {
            File.Exists(path).ShouldBeTrue($"Expected action.yml at {path}");
            var lines = File.ReadAllLines(path);
            var parsed = new ParsedActionYml();

            string? section = null;
            string? currentItem = null;
            var inSteps = false;
            var inStepEnv = false;
            var inRunBlock = false;
            var runIndent = -1;
            var runLines = new List<string>();

            foreach (var rawLine in lines)
            {
                if (inRunBlock)
                {
                    if (string.IsNullOrWhiteSpace(rawLine))
                    {
                        runLines.Add(string.Empty);
                        continue;
                    }

                    var indent = CountIndent(rawLine);
                    if (runIndent < 0)
                        runIndent = indent;

                    if (indent >= runIndent)
                    {
                        runLines.Add(rawLine[runIndent..]);
                        continue;
                    }

                    inRunBlock = false;
                }

                if (string.IsNullOrWhiteSpace(rawLine) || rawLine.TrimStart().StartsWith('#'))
                    continue;

                var lineIndent = CountIndent(rawLine);
                var trimmed = rawLine.Trim();

                if (lineIndent == 0)
                {
                    inSteps = false;
                    inStepEnv = false;
                    currentItem = null;

                    var (key, value) = SplitKeyValue(trimmed);
                    if (string.IsNullOrEmpty(value))
                    {
                        section = key;
                    }
                    else
                    {
                        section = null;
                        parsed.TopLevelScalars[key] = Unquote(value);
                    }
                    continue;
                }

                switch (section)
                {
                    case "branding" when lineIndent == 2:
                    {
                        var (key, value) = SplitKeyValue(trimmed);
                        parsed.Branding[key] = Unquote(value);
                        break;
                    }
                    case "inputs":
                    {
                        if (lineIndent == 2 && trimmed.EndsWith(':'))
                        {
                            currentItem = trimmed[..^1];
                            parsed.Inputs[currentItem] = new Dictionary<string, string>(StringComparer.Ordinal);
                        }
                        else if (lineIndent == 4 && currentItem is not null)
                        {
                            var (key, value) = SplitKeyValue(trimmed);
                            parsed.Inputs[currentItem][key] = Unquote(value);
                        }
                        break;
                    }
                    case "outputs":
                    {
                        if (lineIndent == 2 && trimmed.EndsWith(':'))
                        {
                            currentItem = trimmed[..^1];
                            parsed.Outputs[currentItem] = new Dictionary<string, string>(StringComparer.Ordinal);
                        }
                        else if (lineIndent == 4 && currentItem is not null)
                        {
                            var (key, value) = SplitKeyValue(trimmed);
                            parsed.Outputs[currentItem][key] = Unquote(value);
                        }
                        break;
                    }
                    case "runs":
                    {
                        if (lineIndent == 2)
                        {
                            inStepEnv = false;
                            var (key, value) = SplitKeyValue(trimmed);
                            if (key == "using")
                                parsed.RunsUsing = Unquote(value);
                            else if (key == "steps")
                                inSteps = true;
                        }
                        else if (inSteps)
                        {
                            if (lineIndent == 4 && trimmed.StartsWith("- ", StringComparison.Ordinal))
                            {
                                inStepEnv = false;
                                var (key, value) = SplitKeyValue(trimmed[2..].Trim());
                                if (key == "id")
                                    parsed.StepId = Unquote(value);
                                else if (key == "shell")
                                    parsed.StepShell = Unquote(value);
                            }
                            else if (lineIndent == 6)
                            {
                                inStepEnv = false;
                                var (key, value) = SplitKeyValue(trimmed);
                                if (key == "id")
                                    parsed.StepId = Unquote(value);
                                else if (key == "shell")
                                    parsed.StepShell = Unquote(value);
                                else if (key == "env")
                                    inStepEnv = true;
                                else if (key == "run" && value is "|" or "|-" or "|+")
                                {
                                    inRunBlock = true;
                                    runIndent = -1;
                                }
                            }
                            else if (inStepEnv && lineIndent == 8)
                            {
                                var (key, value) = SplitKeyValue(trimmed);
                                parsed.StepEnv[key] = Unquote(value);
                            }
                        }
                        break;
                    }
                }
            }

            parsed.RunScript = string.Join(Environment.NewLine, runLines).TrimEnd();
            return parsed;
        }

        private static int CountIndent(string line)
        {
            var count = 0;
            while (count < line.Length && line[count] == ' ')
                count++;
            return count;
        }

        private static (string Key, string Value) SplitKeyValue(string trimmed)
        {
            var colon = trimmed.IndexOf(':');
            colon.ShouldBeGreaterThan(0, $"Expected YAML key: value line, got '{trimmed}'");
            var key = trimmed[..colon].Trim();
            var value = colon + 1 < trimmed.Length ? trimmed[(colon + 1)..].Trim() : string.Empty;
            return (key, value);
        }

        private static string Unquote(string value)
        {
            if (value.Length >= 2 &&
                ((value[0] == '\'' && value[^1] == '\'') || (value[0] == '"' && value[^1] == '"')))
            {
                return value[1..^1];
            }

            return value;
        }
    }
}
