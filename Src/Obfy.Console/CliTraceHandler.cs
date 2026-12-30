using System.CommandLine;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Obfy.Core.Models;
using Obfy.Core.Services;

namespace Obfy.Console;

/// <summary>
/// Implements <c>obfy trace</c>: deep framework auto-detection + static reflection-risk analysis
/// + optional traced runtime execution to emit a deterministic zero-breakage exclusion lockfile
/// (<c>obfy.exclusions.json</c>) and optionally merge it directly into <c>obfy.json</c>.
/// </summary>
internal static class CliTraceHandler
{
    private static readonly Regex QualifiedTypeTokenRegex = new(
        @"\b[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){1,}(?:\+[A-Za-z_][A-Za-z0-9_]*)?\b",
        RegexOptions.Compiled);

    internal static Command CreateCommand()
    {
        var inputArg = new Argument<FileInfo[]>("inputs")
        {
            Description = "One or more .NET assembly files (.dll / .exe) to analyze and trace",
            Arity = ArgumentArity.OneOrMore
        };
        var outOpt = new Option<FileInfo>("--out", "-o")
        {
            Description = "Output exclusion lockfile path",
            DefaultValueFactory = _ => new FileInfo("obfy.exclusions.json")
        };
        var mergeOpt = new Option<FileInfo?>("--merge-config")
        {
            Description = "Optional obfy.json file to merge discovered exclusions into"
        };
        var execOpt = new Option<string?>("--exec")
        {
            Description = "Optional test or app command to execute while capturing dynamically referenced type names"
        };
        var jsonOpt = new Option<bool>("--json")
        {
            Description = "Print the generated lockfile JSON to stdout"
        };

        var cmd = new Command("trace", "Analyze frameworks/reflection and emit a zero-breakage exclusion lockfile")
        {
            inputArg,
            outOpt,
            mergeOpt,
            execOpt,
            jsonOpt
        };

        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            var inputs = parseResult.GetValue(inputArg) ?? [];
            var outFile = parseResult.GetValue(outOpt)!;
            var mergeFile = parseResult.GetValue(mergeOpt);
            var execCmd = parseResult.GetValue(execOpt);
            var asJson = parseResult.GetValue(jsonOpt);

            try
            {
                var paths = inputs.Select(f => f.FullName).ToList();
                var observed = new HashSet<string>(StringComparer.Ordinal);

                if (!string.IsNullOrWhiteSpace(execCmd))
                {
                    var captured = await ExecuteAndCaptureTypeTokensAsync(execCmd, cancellationToken).ConfigureAwait(false);
                    foreach (var token in captured)
                        observed.Add(token);
                }

                var generator = new ExclusionLockfileGenerator(new ReflectionRiskAnalyzer());
                var settings = new ObfySettings { Level = ObfuscationLevel.Standard };
                settings.ApplyLevel();

                var lockfile = await generator.GenerateAsync(paths, settings, observed, cancellationToken).ConfigureAwait(false);
                var json = ExclusionLockfileGenerator.Serialize(lockfile);

                if (!string.IsNullOrEmpty(outFile.DirectoryName))
                    Directory.CreateDirectory(outFile.DirectoryName);
                await File.WriteAllTextAsync(outFile.FullName, json, cancellationToken).ConfigureAwait(false);

                var mergedCount = 0;
                if (mergeFile is not null)
                    mergedCount = await ExclusionLockfileGenerator.MergeIntoConfigAsync(mergeFile.FullName, lockfile, cancellationToken).ConfigureAwait(false);

                if (asJson)
                {
                    System.Console.WriteLine(json);
                }
                else
                {
                    System.Console.WriteLine($"Obfy Trace Lockfile written: {outFile.FullName}");
                    System.Console.WriteLine($"  Assemblies analyzed : {lockfile.InputAssemblies.Count}");
                    System.Console.WriteLine($"  Frameworks detected : {(lockfile.DetectedFrameworks.Count == 0 ? "None" : string.Join(", ", lockfile.DetectedFrameworks.Select(f => f.Framework)))}");
                    System.Console.WriteLine($"  Excluded types      : {lockfile.ExcludedTypes.Count}");
                    System.Console.WriteLine($"  Excluded methods    : {lockfile.ExcludedMethods.Count}");
                    if (mergeFile is not null)
                        System.Console.WriteLine($"  Merged into config  : {mergeFile.FullName} (+{mergedCount} new rule(s))");
                }

                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CliConsoleRenderer.WriteCancelled();
                return Program.ExitCodeCancelled;
            }
            catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or IOException or InvalidOperationException)
            {
                System.Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        });

        return cmd;
    }

    private static async Task<HashSet<string>> ExecuteAndCaptureTypeTokensAsync(
        string command,
        CancellationToken cancellationToken)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(isWindows ? "/c" : "-c");
        psi.ArgumentList.Add(command);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start trace command: {command}");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        var combined = await stdoutTask.ConfigureAwait(false) + "\n" + await stderrTask.ConfigureAwait(false);
        foreach (Match match in QualifiedTypeTokenRegex.Matches(combined))
            tokens.Add(match.Value);

        return tokens;
    }
}
