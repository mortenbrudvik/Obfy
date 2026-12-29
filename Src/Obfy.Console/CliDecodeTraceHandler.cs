using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Obfy.Core.Services;

namespace Obfy.Console;

/// <summary>
/// Implements the <c>obfy decode-trace</c> subcommand for de-obfuscating .NET stack traces
/// using one or more Obfy symbol maps and optional remapped private Portable PDBs.
/// </summary>
internal static class CliDecodeTraceHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>
    /// Test seam allowing unit tests to supply redirected stdin text without mutating process-global <see cref="System.Console.In"/>.
    /// </summary>
    internal static Func<CancellationToken, Task<string>>? ReadInputOverride { get; set; }

    internal static Command CreateCommand()
    {
        var mapOption = new Option<string[]>("--map", "-m")
        {
            Description = "Path(s) to Obfy symbol map JSON file(s), JSON report(s), or directory of maps",
            AllowMultipleArgumentsPerToken = true
        };
        var inputOption = new Option<FileInfo?>("--input", "-i")
        {
            Description = "Stack trace file to decode (reads from stdin when omitted)"
        };
        var pdbOption = new Option<string[]>("--pdb")
        {
            Description = "Optional private Portable PDB file(s) for IL-offset source line enrichment",
            AllowMultipleArgumentsPerToken = true
        };
        var formatOption = new Option<string>("--format", "-f")
        {
            Description = "Output format: text or json",
            DefaultValueFactory = _ => "text"
        };
        var outputOption = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Write decoded stack trace to file instead of stdout"
        };

        var command = new Command("decode-trace", "De-obfuscate a .NET stack trace using Obfy symbol map(s)")
        {
            mapOption,
            inputOption,
            pdbOption,
            formatOption,
            outputOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var maps = parseResult.GetValue(mapOption) ?? [];
            var input = parseResult.GetValue(inputOption);
            var pdbs = parseResult.GetValue(pdbOption) ?? [];
            var format = (parseResult.GetValue(formatOption) ?? "text").Trim().ToLowerInvariant();
            var output = parseResult.GetValue(outputOption);

            var err = parseResult.InvocationConfiguration.Error;
            var stdout = parseResult.InvocationConfiguration.Output;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (maps.Length == 0)
                {
                    CliConsoleRenderer.WriteCliError(err, "At least one --map file or directory is required.");
                    return 1;
                }

                if (format is not ("text" or "json"))
                {
                    CliConsoleRenderer.WriteCliError(err, $"Unknown format '{format}'. Valid values: text, json.");
                    return 1;
                }

                string rawTrace;
                if (input is not null)
                {
                    if (!input.Exists)
                    {
                        CliConsoleRenderer.WriteCliError(err, $"Input stack trace file not found: {input.FullName}");
                        return 1;
                    }
                    rawTrace = await File.ReadAllTextAsync(input.FullName, cancellationToken).ConfigureAwait(false);
                }
                else if (ReadInputOverride is not null)
                {
                    rawTrace = await ReadInputOverride(cancellationToken).ConfigureAwait(false);
                }
                else if (System.Console.IsInputRedirected)
                {
                    rawTrace = await System.Console.In.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    CliConsoleRenderer.WriteCliError(err, "Provide --input <file> or pipe a stack trace via stdin.");
                    return 1;
                }

                var decoder = new StackTraceDecoder();
                var symbolMap = await decoder.LoadSymbolMapsAsync(maps, cancellationToken).ConfigureAwait(false);
                var result = decoder.Decode(rawTrace, symbolMap, pdbs.Length > 0 ? pdbs : null);

                var rendered = format == "json"
                    ? JsonSerializer.Serialize(result, JsonOptions)
                    : result.DecodedText;

                if (output is not null)
                {
                    output.Directory?.Create();
                    await File.WriteAllTextAsync(output.FullName, rendered, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync(rendered).ConfigureAwait(false);
                }

                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CliConsoleRenderer.WriteCancelled();
                return Program.ExitCodeCancelled;
            }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or ArgumentException or IOException or JsonException or UnauthorizedAccessException or BadImageFormatException)
            {
                CliConsoleRenderer.WriteCliError(err, ex.Message);
                return 1;
            }
        });

        return command;
    }
}
