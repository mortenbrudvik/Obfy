using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autofac;
using Logging.Core.DependencyInjection;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Services.Solution;
using Spectre.Console;

namespace Obfy.Console;

/// <summary>
/// Implements the <c>obfy analyze</c> subcommand and root <c>--analyze</c> pre-flight reflection/framework scan.
/// </summary>
internal static class CliAnalyzeHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static Command CreateCommand()
    {
        var inputArg = new Argument<FileInfo[]>("input")
        {
            Description = "Assemblies (.dll, .exe, .wasm), projects (.csproj), or solutions (.sln/.slnx) to analyze",
            Arity = ArgumentArity.OneOrMore
        };
        var configOption = new Option<FileInfo?>("--config", "-c")
        {
            Description = "Path to JSON configuration file"
        };
        var levelOption = new Option<string>("--level", "-l")
        {
            Description = "Obfuscation level: minimal, standard, aggressive, or custom",
            DefaultValueFactory = _ => "standard"
        };
        var preservePublicOption = new Option<bool>("--preserve-public")
        {
            Description = "Simulate preservePublicApi=true during risk analysis"
        };
        var formatOption = new Option<string>("--format", "-f")
        {
            Description = "Output format: text or json",
            DefaultValueFactory = _ => "text"
        };
        var outputOption = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Write analysis report to file instead of stdout"
        };

        var command = new Command("analyze", "Run pre-flight framework detection and reflection compatibility risk analysis")
        {
            inputArg,
            configOption,
            levelOption,
            preservePublicOption,
            formatOption,
            outputOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var inputs = parseResult.GetValue(inputArg) ?? [];
            var config = parseResult.GetValue(configOption);
            var level = parseResult.GetValue(levelOption) ?? "standard";
            var preservePublic = parseResult.GetValue(preservePublicOption);
            var format = (parseResult.GetValue(formatOption) ?? "text").Trim().ToLowerInvariant();
            var output = parseResult.GetValue(outputOption);
            var err = parseResult.InvocationConfiguration.Error;
            var stdout = parseResult.InvocationConfiguration.Output;

            if (format is not ("text" or "json"))
            {
                CliConsoleRenderer.WriteCliError(err, $"Unknown format '{format}'. Valid values: text, json.");
                return 1;
            }

            try
            {
                var settings = await CliSettingsLoader.BuildSettingsAsync(
                    config, level,
                    stringEncrypt: false, controlFlow: false, rename: false,
                    antiDebug: false, stripMetadata: false, encryptResources: false,
                    preservePublic: preservePublic, antiTamper: false, antiDecompiler: false,
                    noStringEncrypt: false, noRename: false, antiDump: false,
                    referenceProxy: false, encryptConstants: false, noControlFlow: false,
                    encryptMethods: false, proxyExternal: false, watermarkId: null,
                    virtualize: false, incremental: false,
                    onWarning: message => CliConsoleRenderer.WriteWarning(config?.FullName, message),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return await AnalyzeAsync(inputs, settings, format, output, stdout, err, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CliConsoleRenderer.WriteCancelled();
                return Program.ExitCodeCancelled;
            }
            catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                CliConsoleRenderer.WriteCliError(err, ex.Message);
                return 1;
            }
        });

        return command;
    }

    internal static async Task<int> AnalyzeAsync(
        FileInfo[] inputs,
        ObfySettings settings,
        string format,
        FileInfo? outputFile,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var builder = new ContainerBuilder();
        builder.RegisterModule(new LoggingModule("Obfy.Console", enableConsoleOutput: false));
        builder.RegisterModule<ObfuscationModule>();
        await using var container = builder.Build();

        var riskAnalyzer = container.Resolve<IReflectionRiskAnalyzer>();
        var solutionAnalyzer = container.Resolve<ISolutionAnalyzer>();

        var assemblyPaths = new List<string>();
        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!input.Exists)
            {
                CliConsoleRenderer.WriteCliError(stderr, $"Input file not found: {input.FullName}");
                return 1;
            }

            if (CliOutputPlanner.IsSolutionOrProject(input.FullName))
            {
                var analyzed = solutionAnalyzer.Analyze(input.FullName);
                foreach (var entry in analyzed.Included)
                {
                    if (!string.IsNullOrEmpty(entry.OutputPath) && File.Exists(entry.OutputPath))
                        assemblyPaths.Add(entry.OutputPath);
                }
            }
            else if (CliOutputPlanner.IsAssemblyFile(input.FullName))
            {
                assemblyPaths.Add(input.FullName);
            }
        }

        if (assemblyPaths.Count == 0)
        {
            CliConsoleRenderer.WriteCliError(stderr, "No assembly inputs (.dll, .exe, .wasm) found to analyze.");
            return 1;
        }

        var results = new List<AssemblyAnalysisResult>(assemblyPaths.Count);
        foreach (var path in assemblyPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await riskAnalyzer.AnalyzeFileAsync(path, settings, cancellationToken).ConfigureAwait(false));
        }

        if (format == "json")
        {
            var json = JsonSerializer.Serialize(new
            {
                assemblies = results,
                summary = new
                {
                    assemblyCount = results.Count,
                    autoDetectedFrameworks = results.Sum(static r => r.DetectedFrameworks.Count),
                    highRisks = results.Sum(static r => r.Risks.Count(static f => f.Severity == ReflectionRiskSeverity.High)),
                    mediumRisks = results.Sum(static r => r.Risks.Count(static f => f.Severity == ReflectionRiskSeverity.Medium)),
                    infoRisks = results.Sum(static r => r.Risks.Count(static f => f.Severity == ReflectionRiskSeverity.Info))
                }
            }, JsonOptions);

            if (outputFile is not null)
            {
                outputFile.Directory?.Create();
                await File.WriteAllTextAsync(outputFile.FullName, json, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync(json).ConfigureAwait(false);
            }

            return 0;
        }

        var textReport = RenderText(results);
        if (outputFile is not null)
        {
            outputFile.Directory?.Create();
            await File.WriteAllTextAsync(outputFile.FullName, textReport, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(textReport).ConfigureAwait(false);
        }

        return 0;
    }

    private static string RenderText(IReadOnlyList<AssemblyAnalysisResult> results)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var result in results)
        {
            sb.AppendLine($"=== {Path.GetFileName(result.AssemblyPath)} ({result.TotalTypes} types, {result.TotalMethods} methods) ===");
            if (result.DetectedFrameworks.Count > 0)
            {
                sb.AppendLine("Auto-detected frameworks (rename-only preservation):");
                foreach (var fw in result.DetectedFrameworks)
                {
                    sb.AppendLine($"  - {fw.Framework}: {fw.PreservedTypes} type(s), {fw.PreservedMembers} member(s) [{string.Join(", ", fw.Reasons)}]");
                }
            }
            else
            {
                sb.AppendLine("Auto-detected frameworks: none");
            }

            if (result.Risks.Count > 0)
            {
                sb.AppendLine($"Reflection & compatibility risks ({result.Risks.Count}):");
                foreach (var risk in result.Risks)
                {
                    var suggestion = string.IsNullOrEmpty(risk.SuggestedExclusionPattern)
                        ? string.Empty
                        : $" -> exclude {risk.SuggestedExclusionKind}: {risk.SuggestedExclusionPattern}";
                    sb.AppendLine($"  [{risk.Severity}] {risk.Category} @ {risk.Location}: {risk.Message}{suggestion}");
                }
            }
            else
            {
                sb.AppendLine("Reflection & compatibility risks: none detected");
            }

            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }
}
