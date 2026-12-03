using System.CommandLine;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Spectre.Console;

namespace Obfy.Console;

/// <summary>
/// Console output formatting via Spectre.Console and VS Code problem-matcher diagnostics.
/// </summary>
internal static class CliConsoleRenderer
{
    internal static void PrintBanner()
    {
        AnsiConsole.Write(new FigletText("Obfy")
            .Color(Color.Cyan1));
        AnsiConsole.MarkupLine("[dim]C# Obfuscation Tool[/]");
        AnsiConsole.WriteLine();
    }

    internal static void WriteIgnoredLevelWarning(ParseResult parseResult)
    {
        const string ignored = "--level is ignored because --config was given. The config file sets the options.";
        if (!ReferenceEquals(parseResult.InvocationConfiguration.Output, System.Console.Out))
            parseResult.InvocationConfiguration.Output.WriteLine(ignored);
        else
            AnsiConsole.MarkupLine($"[yellow]{ignored}[/]");
    }

    internal static string FormatLibraryMode(
        bool included,
        bool hintPreservePublic,
        bool forcePreservePublic,
        bool extraUnknownUntilLoad = false)
    {
        if (!included)
            return "No";
        if (forcePreservePublic || hintPreservePublic)
            return "Yes";
        if (extraUnknownUntilLoad)
            return "After load";
        return "No";
    }

    internal static void PrintSessionPlan(
        ProtectionSession session,
        IReadOnlyList<FileInfo> presentExtras,
        IReadOnlyList<FileInfo> missingExtras,
        bool forcePreservePublic)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Project")
            .AddColumn("Status")
            .AddColumn("Output")
            .AddColumn("Library-mode")
            .AddColumn("RuntimeProfile");

        foreach (var entry in session.Entries)
        {
            var status = entry.IsIncluded
                ? "Included"
                : entry.SkipMessage ?? entry.SkipReason.ToString();
            table.AddRow(
                Markup.Escape(entry.ProjectName),
                Markup.Escape(status),
                Markup.Escape(entry.OutputPath ?? ""),
                FormatLibraryMode(entry.IsIncluded, entry.Hints.PreservePublicApi, forcePreservePublic),
                entry.Hints.RuntimeProfile.ToString());
        }

        foreach (var extra in presentExtras)
        {
            table.AddRow(
                Markup.Escape(Path.GetFileNameWithoutExtension(extra.Name)),
                "Included",
                Markup.Escape(extra.FullName),
                FormatLibraryMode(included: true, hintPreservePublic: false, forcePreservePublic, extraUnknownUntilLoad: true),
                RuntimeProfile.Default.ToString());
        }

        foreach (var extra in missingExtras)
        {
            table.AddRow(
                Markup.Escape(Path.GetFileNameWithoutExtension(extra.Name)),
                "Missing",
                Markup.Escape(extra.FullName),
                FormatLibraryMode(included: false, hintPreservePublic: false, forcePreservePublic),
                RuntimeProfile.Default.ToString());
        }

        AnsiConsole.Write(table);
    }

    internal static void DisplaySuccess(string fileName, ObfuscationResult result)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Metric")
            .AddColumn("Value");

        table.AddRow("Status", "[green]Success[/]");
        table.AddRow("File", Markup.Escape(fileName));
        table.AddRow("Output", Markup.Escape(result.OutputPath ?? "N/A"));
        table.AddRow("Duration", $"{result.ElapsedTime.TotalMilliseconds:F0}ms");

        if (result.Statistics.TotalTransformations > 0)
        {
            table.AddRow("Strings Encrypted", result.Statistics.StringsEncrypted.ToString());
            table.AddRow("Resources Encrypted", result.Statistics.ResourcesEncrypted.ToString());
            table.AddRow("Types Renamed", result.Statistics.TypesRenamed.ToString());
            table.AddRow("Methods Renamed", result.Statistics.MethodsRenamed.ToString());
            table.AddRow("Control Flow", result.Statistics.MethodsControlFlowObfuscated.ToString());
            table.AddRow("Protections", result.Statistics.ProtectionsApplied.ToString());
            table.AddRow("Metadata Removed", result.Statistics.MetadataItemsRemoved.ToString());
            table.AddRow("[bold]Total Transformations[/]", $"[bold]{result.Statistics.TotalTransformations}[/]");
        }

        AnsiConsole.Write(table);

        // Surface skipped items and warnings in normal output (not only in --report) so partial
        // protection or a protection that cannot take effect is never silently reported as success.
        if (result.SkippedItems.Count > 0)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {result.SkippedItems.Count} item(s) were skipped and left unobfuscated:[/]");
            foreach (var group in result.SkippedItems
                         .GroupBy(s => s.Details ?? s.Reason.ToString())
                         .OrderByDescending(g => g.Count()))
            {
                AnsiConsole.MarkupLine($"  [yellow]- {Markup.Escape(group.Key)}: {group.Count()}[/]");
            }
        }

        foreach (var warning in result.Warnings)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(warning)}[/]");
            WriteProblem(result.InputPath ?? fileName, "warning", warning);
        }
    }

    internal static void DisplayError(string fileName, ObfuscationResult result)
    {
        AnsiConsole.MarkupLine($"[red]Failed to obfuscate {Markup.Escape(fileName)}[/]");
        AnsiConsole.MarkupLine($"[red]Error: {Markup.Escape(result.ErrorMessage ?? "")}[/]");
        WriteProblem(result.InputPath ?? fileName, "error", result.ErrorMessage ?? "Obfuscation failed.");

        if (result.Exception != null)
        {
            AnsiConsole.WriteException(result.Exception);
        }
    }

    /// <summary>Prints each collision (the red error and one problem-matcher line) and says whether there was one.</summary>
    internal static bool RefuseCollidingPaths(IReadOnlyList<PathCollision> collisions)
    {
        foreach (var collision in collisions)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(collision.Message)}[/]");
            WriteProblem(collision.File, "error", collision.Message);
        }

        return collisions.Count > 0;
    }

    internal static void WriteWarning(string? file, string message)
    {
        AnsiConsole.MarkupLine($"[yellow]Warning: {Markup.Escape(message)}[/]");
        WriteProblem(file ?? "", "warning", message);
    }

    internal static void WriteCliError(TextWriter errorWriter, string message) =>
        errorWriter.WriteLine(message);

    internal static void WriteCancelled() => AnsiConsole.MarkupLine("[yellow]Cancelled[/]");

    internal static void WriteProblem(string file, string severity, string message) =>
        System.Console.WriteLine(ProblemMatcherLine.Format(file, severity, message));
}
