using System.CommandLine;
using System.Text.Json;
using System.Xml;
using Autofac;
using Logging.Core.DependencyInjection;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Services;
using Obfy.Core.Services.Reporting;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Spectre.Console;

namespace Obfy.Console;

/// <summary>
/// Orchestrates CLI obfuscation runs across single/source, merge, loose closed-set, and solution/project modes.
/// </summary>
internal static class CliExecutionRunner
{
    internal static async Task<int> HandleRootCommandAsync(
        ParseResult parseResult, CliOptions options, CancellationToken cancellationToken)
    {
        var input = parseResult.GetValue(options.InputArgument);
        var output = parseResult.GetValue(options.OutputOption);
        var config = parseResult.GetValue(options.ConfigOption);
        var level = parseResult.GetValue(options.LevelOption);
        if (config != null && parseResult.GetResult(options.LevelOption) is { Implicit: false })
            CliConsoleRenderer.WriteIgnoredLevelWarning(parseResult);

        var stringEncrypt = parseResult.GetValue(options.StringEncryptOption);
        var controlFlow = parseResult.GetValue(options.ControlFlowOption);
        var rename = parseResult.GetValue(options.RenameOption);
        var antiDebug = parseResult.GetValue(options.AntiDebugOption);
        var antiTamper = parseResult.GetValue(options.AntiTamperOption);
        var antiDecompiler = parseResult.GetValue(options.AntiDecompilerOption);
        var antiDump = parseResult.GetValue(options.AntiDumpOption);
        var referenceProxy = parseResult.GetValue(options.ReferenceProxyOption);
        var proxyExternal = parseResult.GetValue(options.ProxyExternalOption);
        var encryptMethods = parseResult.GetValue(options.EncryptMethodsOption);
        var noStringEncrypt = parseResult.GetValue(options.NoStringEncryptOption);
        var noRename = parseResult.GetValue(options.NoRenameOption);
        var noControlFlow = parseResult.GetValue(options.NoControlFlowOption);
        var stripMetadata = parseResult.GetValue(options.StripMetadataOption);
        var encryptResources = parseResult.GetValue(options.EncryptResourcesOption);
        var encryptConstants = parseResult.GetValue(options.EncryptConstantsOption);
        var preservePublic = parseResult.GetValue(options.PreservePublicOption);
        var map = parseResult.GetValue(options.MapOption);
        var report = parseResult.GetValue(options.ReportOption);
        var dryRun = parseResult.GetValue(options.DryRunOption);
        var verbose = parseResult.GetValue(options.VerboseOption);
        var noLogo = parseResult.GetValue(options.NoLogoOption);
        var merge = parseResult.GetValue(options.MergeOption);
        var internalize = parseResult.GetValue(options.InternalizeOption);
        var watermarkId = parseResult.GetValue(options.WatermarkIdOption);
        var virtualize = parseResult.GetValue(options.VirtualizeOption);
        var nativeVm = parseResult.GetValue(options.NativeVmOption);
        var polymorphicHost = parseResult.GetValue(options.PolymorphicHostOption);
        var incremental = parseResult.GetValue(options.IncrementalOption);
        var privatePdb = parseResult.GetValue(options.PrivatePdbOption);
        var analyze = parseResult.GetValue(options.AnalyzeOption);
        var raspDebugCallback = parseResult.GetValue(options.RaspDebugCallbackOption);
        var raspTamperCallback = parseResult.GetValue(options.RaspTamperCallbackOption);
        var raspExpirationCallback = parseResult.GetValue(options.RaspExpirationCallbackOption);
        var raspSuppressDefault = parseResult.GetValue(options.RaspSuppressDefaultOption);
        var expires = parseResult.GetValue(options.ExpiresOption);
        var reproducible = parseResult.GetValue(options.ReproducibleOption);
        var seed = parseResult.GetValue(options.SeedOption);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!noLogo)
                CliConsoleRenderer.PrintBanner();

            var settings = await CliSettingsLoader.BuildSettingsAsync(
                config, level ?? "standard", stringEncrypt, controlFlow, rename,
                antiDebug, stripMetadata, encryptResources, preservePublic,
                antiTamper, antiDecompiler, noStringEncrypt, noRename,
                antiDump, referenceProxy, encryptConstants, noControlFlow, encryptMethods, proxyExternal,
                watermarkId, virtualize, incremental,
                onWarning: message => CliConsoleRenderer.WriteWarning(config?.FullName, message),
                cancellationToken: cancellationToken,
                privatePdbDirectory: privatePdb).ConfigureAwait(false);

            if (nativeVm)
            {
                settings.Virtualization.Enabled = true;
                settings.Virtualization.NativeVm = true;
                settings.Packing.PolymorphicKeySchedule = true;
            }
            if (polymorphicHost)
            {
                settings.Packing.PolymorphicKeySchedule = true;
            }
            if (!string.IsNullOrWhiteSpace(raspDebugCallback))
            {
                settings.Protection.AntiDebug = true;
                settings.Protection.Rasp.DebugCallback = raspDebugCallback.Trim();
            }
            if (!string.IsNullOrWhiteSpace(raspTamperCallback))
            {
                settings.Protection.AntiTamper.Enabled = true;
                settings.Protection.Rasp.TamperCallback = raspTamperCallback.Trim();
            }
            if (!string.IsNullOrWhiteSpace(raspExpirationCallback))
            {
                settings.Protection.Rasp.ExpirationCallback = raspExpirationCallback.Trim();
            }
            if (raspSuppressDefault)
            {
                settings.Protection.Rasp.SuppressDefaultAction = true;
            }
            if (!string.IsNullOrWhiteSpace(expires))
            {
                settings.Protection.Rasp.ExpirationDateUtc = expires.Trim();
            }
            if (reproducible)
            {
                settings.Reproducible = true;
            }
            if (!string.IsNullOrWhiteSpace(seed))
            {
                settings.Reproducible = true;
                settings.Seed = seed.Trim();
            }

            if (analyze)
            {
                var format = report is not null && Path.GetExtension(report.FullName).Equals(".json", StringComparison.OrdinalIgnoreCase)
                    ? "json"
                    : "text";
                return await CliAnalyzeHandler.AnalyzeAsync(
                    input ?? [],
                    settings,
                    format,
                    report,
                    parseResult.InvocationConfiguration.Output,
                    parseResult.InvocationConfiguration.Error,
                    cancellationToken).ConfigureAwait(false);
            }

            // --merge turns merging on; assemblyMerge.enabled in a -c file does the same. --internalize only
            // overrides assemblyMerge.internalize when it was typed: its default must not overwrite the config.
            if (merge)
                settings.AssemblyMerge.Enabled = true;
            if (parseResult.GetResult(options.InternalizeOption) is { Implicit: false })
                settings.AssemblyMerge.Internalize = internalize;

            merge = settings.AssemblyMerge.Enabled;
            if (merge && !parseResult.GetValue(options.MergeOption)
                && (input ?? []).Length < 2 && !(input ?? []).Any(static i => CliOutputPlanner.IsSolutionOrProject(i.FullName)))
            {
                // A config shared across runs must not break a single-file run (the desktop app falls back the same way).
                CliConsoleRenderer.WriteWarning(config?.FullName,
                    "assemblyMerge.enabled is set but only one input was given; obfuscating it without merging.");
                merge = false;
            }

            return await RunObfuscationAsync(
                input ?? [], output, settings, map, report, config, dryRun, verbose, merge, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CliConsoleRenderer.WriteCancelled();
            return Program.ExitCodeCancelled;
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or InvalidOperationException or JsonException or XmlException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
            return 1;
        }
    }

    private static async Task<int> RunObfuscationAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        FileInfo? mapFile,
        FileInfo? reportFile,
        FileInfo? configFile,
        bool dryRun,
        bool verbose,
        bool merge,
        CancellationToken cancellationToken)
    {
        var solutionFiles = inputs.Where(static i => CliOutputPlanner.IsSolutionFile(i.FullName)).ToList();
        if (solutionFiles.Count > 1)
        {
            const string onlyOne = "Only one solution file can be obfuscated per run.";
            AnsiConsole.MarkupLine($"[red]{onlyOne}[/]");
            CliConsoleRenderer.WriteProblem(solutionFiles[0].FullName, "error", onlyOne);
            return 1;
        }

        // The map and the report are written after the run, so nothing else would compare them with the files the run
        // reads. Refuse before any work: the listed inputs, the -c file, and each other.
        if (CliConsoleRenderer.RefuseCollidingPaths(RunPathGuard.Find(
                mapFile, reportFile,
                () =>
                [
                    new ProtectedPaths(PathRole.Input, inputs.Select(static i => i.FullName)),
                    new ProtectedPaths(PathRole.Config, [configFile?.FullName]),
                    new ProtectedPaths(PathRole.SigningKey, [settings.Signing.KeyFile]),

                    // Packing reads the runtime configuration beside each assembly it packs (a merge packs a temporary file).
                    new ProtectedPaths(
                        PathRole.Dependency,
                        merge ? [] : RunPathGuard.PackingReads(inputs.Select(static i => i.FullName).Where(CliOutputPlanner.IsAssemblyFile), settings))
                ],
                compareMapWithReport: true)))
        {
            return 1;
        }

        var builder = new ContainerBuilder();
        builder.RegisterModule(new LoggingModule("Obfy.Console", enableConsoleOutput: verbose));
        builder.RegisterModule<ObfuscationModule>();
        await using var container = builder.Build();

        var service = container.Resolve<IObfuscationService>();
        var reportService = container.Resolve<IReportService>();
        var analyzer = container.Resolve<ISolutionAnalyzer>();

        var allSymbols = new Dictionary<string, string>();
        var successfulResults = new List<(ObfuscationResult Result, ObfySettings Settings)>();
        var anyFailed = false;
        var runOptions = RunOptionsFor(mapFile, reportFile);

        if (inputs.Any(static i => CliOutputPlanner.IsSolutionOrProject(i.FullName)))
        {
            return await RunClosedSetSessionAsync(
                inputs, output, settings, mapFile, reportFile, dryRun, merge,
                service, reportService, analyzer, cancellationToken).ConfigureAwait(false);
        }

        if (merge && inputs.Length < 2)
        {
            const string needTwo = "Merge requires at least two input assemblies.";
            AnsiConsole.MarkupLine($"[red]{needTwo}[/]");
            CliConsoleRenderer.WriteProblem(inputs.FirstOrDefault()?.FullName ?? "", "error", needTwo);
            return 1;
        }

        // Every output of these modes is known now; the closed-set modes check theirs where they plan them.
        if (merge || !CliOutputPlanner.ShouldUseLooseClosedSet(inputs))
        {
            if (CliConsoleRenderer.RefuseCollidingPaths(RunPathGuard.Find(
                    mapFile, reportFile,
                    () => [new ProtectedPaths(
                        PathRole.Output,
                        merge ? CliOutputPlanner.PlanMergeOutputs(inputs, output, settings) : CliOutputPlanner.PlanStandardOutputs(inputs, output, settings))])))
            {
                return 1;
            }
        }

        if (merge)
        {
            anyFailed = await RunMergeObfuscationAsync(inputs, output, settings, runOptions, allSymbols, successfulResults, service, dryRun, cancellationToken).ConfigureAwait(false);
        }
        else if (CliOutputPlanner.ShouldUseLooseClosedSet(inputs))
        {
            return await RunLooseClosedSetAsync(
                inputs, output, settings, mapFile, reportFile, dryRun,
                service, reportService, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            anyFailed = await RunStandardObfuscationAsync(inputs, output, settings, runOptions, allSymbols, successfulResults, service, dryRun, cancellationToken).ConfigureAwait(false);
        }

        // The plan above is what the run was going to write. This is what it wrote.
        if (CliConsoleRenderer.RefuseCollidingPaths(RunPathGuard.FindForResults(mapFile, reportFile, successfulResults.Select(static pair => pair.Result))))
            return 1;

        var reportSettings = successfulResults.Count > 0 ? successfulResults[0].Settings : settings;
        await WriteMapAndReportAsync(
            mapFile,
            reportFile,
            allSymbols,
            successfulResults.Select(static pair => pair.Result).ToList(),
            reportSettings,
            service,
            reportService,
            cancellationToken).ConfigureAwait(false);

        AnsiConsole.WriteLine();
        if (anyFailed)
        {
            AnsiConsole.MarkupLine("[red]Obfuscation finished with errors.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine("[green]Obfuscation complete![/]");
        return 0;
    }

    private static async Task<int> RunClosedSetSessionAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        FileInfo? mapFile,
        FileInfo? reportFile,
        bool dryRun,
        bool merge,
        IObfuscationService service,
        IReportService reportService,
        ISolutionAnalyzer analyzer,
        CancellationToken cancellationToken)
    {
        var sessionPaths = new List<FileInfo>();
        var extraAssemblies = new List<FileInfo>();
        var skippedSource = false;

        foreach (var input in inputs)
        {
            if (CliOutputPlanner.IsSolutionOrProject(input.FullName))
            {
                sessionPaths.Add(input);
                continue;
            }

            if (CliOutputPlanner.IsAssemblyFile(input.FullName))
            {
                extraAssemblies.Add(input);
                continue;
            }

            if (CliOutputPlanner.IsSourceFile(input.FullName))
                skippedSource = true;
        }

        var entries = new List<ProjectProtectionEntry>();
        foreach (var path in sessionPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var analyzed = analyzer.Analyze(path.FullName);
            entries.AddRange(analyzed.Entries);
        }

        var session = new ProtectionSession
        {
            SourcePath = sessionPaths[0].FullName,
            Entries = entries
        };

        if (skippedSource)
        {
            AnsiConsole.MarkupLine(
                "[yellow]Source files are not part of a solution session and were skipped.[/]");
        }

        var presentExtras = extraAssemblies.Where(static e => File.Exists(e.FullName)).ToList();
        var missingExtras = extraAssemblies.Where(static e => !File.Exists(e.FullName)).ToList();
        foreach (var missing in missingExtras)
        {
            AnsiConsole.MarkupLine($"[red]File not found: {Markup.Escape(missing.FullName)}[/]");
            CliConsoleRenderer.WriteProblem(missing.FullName, "error", "File not found");
        }

        CliConsoleRenderer.PrintSessionPlan(
            session, presentExtras, missingExtras, settings.SymbolRenaming.PreservePublicApi);

        if (missingExtras.Count > 0)
            return 1;

        var closedSetInputs = new List<ClosedSetInput>();
        foreach (var entry in session.Included)
            closedSetInputs.Add(ClosedSetInput.FromIncluded(entry));

        foreach (var extra in presentExtras)
            closedSetInputs.Add(ClosedSetInput.From(extra.FullName));

        if (closedSetInputs.Count == 0)
        {
            const string noOutputs = "No built outputs found. Build the ship set (Release) and retry.";
            AnsiConsole.MarkupLine($"[red]{noOutputs}[/]");
            CliConsoleRenderer.WriteProblem(session.SourcePath, "error", noOutputs);
            return 2;
        }

        var useMerge = merge && closedSetInputs.Count >= 2;

        // The session reads the project files and the built outputs it lists, and writes under the output folder.
        var sessionFolder = output?.FullName ?? CliOutputPlanner.DefaultClosedSetFolder(session.SourcePath);
        if (CliConsoleRenderer.RefuseCollidingPaths(RunPathGuard.Find(
                mapFile, reportFile,
                () =>
                [
                    new ProtectedPaths(PathRole.SessionFile, session.Entries.SelectMany(static e => new[] { e.ProjectPath, e.OutputPath })),
                    new ProtectedPaths(
                        PathRole.Dependency,
                        useMerge ? [] : RunPathGuard.PackingReads(closedSetInputs.Select(static i => i.AssemblyPath), settings)),
                    new ProtectedPaths(
                        PathRole.Output,
                        CliOutputPlanner.PlanClosedSetOutputs([.. closedSetInputs.Select(static i => i.AssemblyPath)], sessionFolder, useMerge, settings))
                ])))
        {
            return 1;
        }

        if (merge && !useMerge)
        {
            AnsiConsole.MarkupLine(
                "[yellow]Merge requires at least two included assemblies; continuing as a closed set.[/]");
        }

        if (useMerge)
            AnsiConsole.MarkupLine("[cyan]Merging included assemblies into one before obfuscating.[/]");

        if (dryRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }

        var outputDir = output?.FullName;
        if (string.IsNullOrEmpty(outputDir))
        {
            outputDir = CliOutputPlanner.DefaultClosedSetFolder(session.SourcePath);
            AnsiConsole.MarkupLine($"[cyan]Output directory:[/] {Markup.Escape(outputDir)}");
        }

        if (useMerge)
        {
            var orderedPaths = CliOutputPlanner.OrderForMerge([.. closedSetInputs.Select(static i => i.AssemblyPath)]);
            var outputPath = Path.Combine(outputDir, Path.GetFileName(orderedPaths[0]));
            var mergeResult = await service.MergeAndObfuscateAsync(
                orderedPaths,
                outputPath,
                settings,
                RunOptionsFor(mapFile, reportFile),
                cancellationToken).ConfigureAwait(false);

            if (!mergeResult.Success)
            {
                CliConsoleRenderer.DisplayError("Merge", mergeResult);
                return 1;
            }

            CliConsoleRenderer.DisplaySuccess($"Merged ({closedSetInputs.Count} assemblies)", mergeResult);
            if (CliConsoleRenderer.RefuseCollidingPaths(RunPathGuard.FindForResults(mapFile, reportFile, [mergeResult])))
                return 1;
            await WriteMapAndReportAsync(mapFile, reportFile, mergeResult.SymbolMap, [mergeResult], settings, service, reportService, cancellationToken)
                .ConfigureAwait(false);
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[green]Obfuscation complete![/]");
            return 0;
        }

        var result = await service.ObfuscateClosedSetAsync(
            closedSetInputs, outputDir, settings, forcePreservePublic: settings.SymbolRenaming.PreservePublicApi, cancellationToken)
            .ConfigureAwait(false);

        return await WriteClosedSetOutcomeAsync(
            result, session.SourcePath, mapFile, reportFile, settings, service, reportService, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RunLooseClosedSetAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        FileInfo? mapFile,
        FileInfo? reportFile,
        bool dryRun,
        IObfuscationService service,
        IReportService reportService,
        CancellationToken cancellationToken)
    {
        var present = inputs.Where(static i => CliOutputPlanner.IsAssemblyFile(i.FullName) && File.Exists(i.FullName)).ToList();
        var missing = inputs.Where(static i => CliOutputPlanner.IsAssemblyFile(i.FullName) && !File.Exists(i.FullName)).ToList();
        var skippedSource = new List<FileInfo>();
        var skippedOther = new List<FileInfo>();
        foreach (var input in inputs)
        {
            if (CliOutputPlanner.IsAssemblyFile(input.FullName) || CliOutputPlanner.IsSolutionOrProject(input.FullName))
                continue;
            if (CliOutputPlanner.IsSourceFile(input.FullName))
                skippedSource.Add(input);
            else
                skippedOther.Add(input);
        }

        foreach (var file in missing)
        {
            AnsiConsole.MarkupLine($"[red]File not found: {Markup.Escape(file.FullName)}[/]");
            CliConsoleRenderer.WriteProblem(file.FullName, "error", "File not found");
        }
        foreach (var file in skippedSource)
            AnsiConsole.MarkupLine(
                $"[yellow]Source files are not part of a closed set and were skipped: {Markup.Escape(file.FullName)}[/]");
        foreach (var file in skippedOther)
            AnsiConsole.MarkupLine(
                $"[yellow]Ignoring non-assembly input: {Markup.Escape(file.FullName)}[/]");

        // Not reachable from the command line: this runs only when ShouldUseLooseClosedSet found two assemblies on disk. It stays
        // because that check and this one are two File.Exists passes, and a file that vanishes in between must end the run with
        // a message instead of an IndexOutOfRangeException at present[0] below. There is no test: nothing but that race gets here.
        if (present.Count == 0)
        {
            const string noAssemblies = "No assemblies found.";
            AnsiConsole.MarkupLine($"[red]{noAssemblies}[/]");

            // A missing assembly already has its own line; this is for a list with no assembly in it.
            if (missing.Count == 0)
                CliConsoleRenderer.WriteProblem(inputs.FirstOrDefault()?.FullName ?? "", "error", noAssemblies);
            return 2;
        }

        var hints = new ProjectSettingsHints();
        var entries = present.Select(f => ProjectProtectionEntry.Included(
            f.FullName,
            Path.GetFileNameWithoutExtension(f.Name),
            f.FullName,
            hints)).ToList();

        var session = new ProtectionSession
        {
            SourcePath = present[0].FullName,
            Entries = entries
        };

        cancellationToken.ThrowIfCancellationRequested();
        CliConsoleRenderer.PrintSessionPlan(session, [], missing, settings.SymbolRenaming.PreservePublicApi);

        if (missing.Count > 0)
        {
            AnsiConsole.MarkupLine("[red]Closed-set obfuscation requires every listed assembly to exist.[/]");
            return 1;
        }

        var closedSetInputs = session.Included.Select(ClosedSetInput.FromIncluded).ToList();

        if (CliConsoleRenderer.RefuseCollidingPaths(RunPathGuard.Find(
                mapFile, reportFile,
                () => [new ProtectedPaths(
                    PathRole.Output,
                    CliOutputPlanner.PlanClosedSetOutputs(
                        [.. present.Select(static f => f.FullName)],
                        output?.FullName ?? CliOutputPlanner.DefaultClosedSetFolder(present[0].FullName),
                        merged: false,
                        settings))])))
        {
            return 1;
        }

        if (dryRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }

        var outputDir = output?.FullName;
        if (string.IsNullOrEmpty(outputDir))
        {
            outputDir = CliOutputPlanner.DefaultClosedSetFolder(present[0].FullName);
            AnsiConsole.MarkupLine($"[cyan]Output directory:[/] {Markup.Escape(outputDir)}");
        }

        var result = await service.ObfuscateClosedSetAsync(
            closedSetInputs, outputDir, settings, forcePreservePublic: settings.SymbolRenaming.PreservePublicApi, cancellationToken)
            .ConfigureAwait(false);

        return await WriteClosedSetOutcomeAsync(
            result, present[0].FullName, mapFile, reportFile, settings, service, reportService, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="problemFile">What a failure that names no file is filed against: the solution or project file, or the first input of a loose set.</param>
    private static async Task<int> WriteClosedSetOutcomeAsync(
        ClosedSetResult result,
        string problemFile,
        FileInfo? mapFile,
        FileInfo? reportFile,
        ObfySettings settings,
        IObfuscationService service,
        IReportService reportService,
        CancellationToken cancellationToken)
    {
        foreach (var failure in result.LoadFailures)
        {
            AnsiConsole.MarkupLine(
                $"[red]Failed to load {Markup.Escape(failure.Path)}: {Markup.Escape(failure.Message)}[/]");
            CliConsoleRenderer.WriteProblem(failure.Path, "error", $"Failed to load assembly: {failure.Message}");
        }

        if (!result.Success)
        {
            var failure = result.ErrorMessage ?? "Closed-set obfuscation failed.";
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(failure)}[/]");
            var failedModules = result.ModuleResults.Where(static m => !m.Success).ToList();
            foreach (var module in failedModules)
                CliConsoleRenderer.DisplayError(Path.GetFileName(module.InputPath) ?? "module", module);

            // A load failure or a failed module has its own line against its file. A failure that names none (an input
            // that is already protected, an output collision, the signing key, the settings) would otherwise leave the
            // Problems panel empty.
            if (result.LoadFailures.Count == 0 && failedModules.Count == 0)
                CliConsoleRenderer.WriteProblem(problemFile, "error", failure);
            return 1;
        }

        foreach (var module in result.ModuleResults)
        {
            var name = Path.GetFileName(module.OutputPath ?? module.InputPath) ?? "module";
            CliConsoleRenderer.DisplaySuccess(name, module);
        }

        if (CliConsoleRenderer.RefuseCollidingPaths(RunPathGuard.FindForResults(mapFile, reportFile, result.ModuleResults)))
            return 1;

        await WriteMapAndReportAsync(
            mapFile, reportFile, result.SymbolMap, result.ModuleResults, settings, service, reportService, cancellationToken)
            .ConfigureAwait(false);

        AnsiConsole.WriteLine();
        if (result.LoadFailures.Count > 0)
        {
            AnsiConsole.MarkupLine("[red]Closed-set finished with load failures. No modules were written.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine("[green]Obfuscation complete![/]");
        return 0;
    }

    private static async Task<bool> RunMergeObfuscationAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        ObfuscationRunOptions runOptions,
        Dictionary<string, string> allSymbols,
        List<(ObfuscationResult Result, ObfySettings Settings)> successfulResults,
        IObfuscationService service,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var outputPath = CliOutputPlanner.MergeOutputPath(inputs, output);

        var inputNames = string.Join(", ", inputs.Select(i => i.Name));
        AnsiConsole.MarkupLine($"[cyan]Merging assemblies:[/] {Markup.Escape(inputNames)}");

        if (dryRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AnsiConsole.MarkupLine($"[yellow]Dry run:[/] Would merge and obfuscate {inputs.Length} assemblies");
            return false;
        }

        var failed = false;
        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Merging and obfuscating...", async _ =>
            {
                var inputPaths = inputs.Select(i => i.FullName).ToArray();

                var result = await service.MergeAndObfuscateAsync(
                    inputPaths,
                    outputPath,
                    settings,
                    runOptions,
                    cancellationToken).ConfigureAwait(false);

                if (result.Success)
                {
                    CliConsoleRenderer.DisplaySuccess($"Merged ({inputs.Length} assemblies)", result);
                    successfulResults.Add((result, settings));

                    foreach (var (key, value) in result.SymbolMap)
                    {
                        allSymbols[key] = value;
                    }
                }
                else
                {
                    CliConsoleRenderer.DisplayError("Merge", result);
                    failed = true;
                }
            }).ConfigureAwait(false);
        return failed;
    }

    private static async Task<bool> RunStandardObfuscationAsync(
        FileInfo[] inputs,
        DirectoryInfo? output,
        ObfySettings settings,
        ObfuscationRunOptions runOptions,
        Dictionary<string, string> allSymbols,
        List<(ObfuscationResult Result, ObfySettings Settings)> successfulResults,
        IObfuscationService service,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var failed = false;
        var perModuleMaps = new List<(string Label, IReadOnlyDictionary<string, string> Map)>();
        await AnsiConsole.Progress()
            .AutoClear(false)
            .Columns(
                new TaskDescriptionColumn(),
                new ProgressBarColumn(),
                new PercentageColumn(),
                new SpinnerColumn())
            .StartAsync(async ctx =>
            {
                var presentSources = inputs
                    .Where(static input => CliOutputPlanner.IsSourceFile(input.FullName) && input.Exists)
                    .Select(static input => input.FullName)
                    .ToArray();
                if (presentSources.Length >= 2)
                {
                    var sourceTask = ctx.AddTask("[cyan]source files[/]");
                    if (dryRun)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AnsiConsole.MarkupLine(
                            $"[yellow]Dry run:[/] Would obfuscate {presentSources.Length} source files as one compilation");
                    }
                    else
                    {
                        var combined = await service.ObfuscateSourcesAsync(
                            presentSources, output?.FullName, settings, cancellationToken).ConfigureAwait(false);
                        if (combined.Success)
                        {
                            CliConsoleRenderer.DisplaySuccess($"{presentSources.Length} source files", combined);
                            successfulResults.Add((combined, settings));
                            if (combined.SymbolMap.Count > 0)
                                perModuleMaps.Add(("sources", combined.SymbolMap));
                        }
                        else
                        {
                            CliConsoleRenderer.DisplayError("source files", combined);
                            failed = true;
                        }
                    }

                    sourceTask.Increment(100);
                }

                foreach (var input in inputs)
                {
                    if (presentSources.Length >= 2 && CliOutputPlanner.IsSourceFile(input.FullName) && input.Exists)
                        continue;

                    var task = ctx.AddTask($"[cyan]{Markup.Escape(input.Name)}[/]");

                    if (!input.Exists)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AnsiConsole.MarkupLine($"[red]File not found: {Markup.Escape(input.FullName)}[/]");
                        CliConsoleRenderer.WriteProblem(input.FullName, "error", "File not found");
                        task.Increment(100);
                        failed = true;
                        continue;
                    }

                    var outputPath = output != null
                        ? Path.Combine(output.FullName, input.Name)
                        : null;

                    if (dryRun)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AnsiConsole.MarkupLine($"[yellow]Dry run:[/] Would obfuscate {Markup.Escape(input.Name)}");
                        task.Increment(100);
                        continue;
                    }

                    var result = await service.ObfuscateAsync(
                        input.FullName,
                        outputPath,
                        settings,
                        runOptions,
                        cancellationToken).ConfigureAwait(false);

                    task.Increment(100);

                    if (result.Success)
                    {
                        CliConsoleRenderer.DisplaySuccess(input.Name, result);
                        successfulResults.Add((result, settings));
                        if (result.SymbolMap.Count > 0)
                            perModuleMaps.Add((input.Name, result.SymbolMap));
                    }
                    else
                    {
                        CliConsoleRenderer.DisplayError(input.Name, result);
                        failed = true;
                    }
                }
            }).ConfigureAwait(false);
        foreach (var (key, value) in SymbolMapMerger.Merge(perModuleMaps))
            allSymbols[key] = value;
        return failed;
    }

    /// <summary>
    /// What this invocation reads from a result that the incremental cache cannot supply. The symbol map holds the
    /// original names, so the cache never stores it: <c>--map</c> needs it. <c>--report</c> lists the symbols, the
    /// skipped items and the warning texts, none of which the cache keeps. With either, a run that could have been
    /// skipped is done again when the cached run had any of what is needed.
    /// </summary>
    private static ObfuscationRunOptions RunOptionsFor(FileInfo? mapFile, FileInfo? reportFile) =>
        new() { NeedsSymbolMap = mapFile is not null, NeedsReport = reportFile is not null };

    private static async Task WriteMapAndReportAsync(
        FileInfo? mapFile,
        FileInfo? reportFile,
        Dictionary<string, string> symbolMap,
        IReadOnlyList<ObfuscationResult> reportSources,
        ObfySettings settings,
        IObfuscationService service,
        IReportService reportService,
        CancellationToken cancellationToken = default)
    {
        if (mapFile != null && symbolMap.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await service.WriteSymbolMapAsync(symbolMap, mapFile.FullName).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Symbol map written to {Markup.Escape(mapFile.FullName)}[/]");
        }

        if (reportFile != null && reportSources.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lowerName = reportFile.FullName.ToLowerInvariant();
            var format = lowerName.EndsWith(".sarif", StringComparison.Ordinal) || lowerName.EndsWith(".sarif.json", StringComparison.Ordinal)
                ? ReportFormat.Sarif
                : lowerName.EndsWith(".cdx.json", StringComparison.Ordinal) || lowerName.EndsWith(".sbom.json", StringComparison.Ordinal)
                    ? ReportFormat.CycloneDxSbom
                    : Path.GetExtension(lowerName) == ".json"
                        ? ReportFormat.Json
                        : ReportFormat.Html;
            var report = reportService.BuildCombinedReport(reportSources, settings);
            await reportService.GenerateReportAsync(report, reportFile.FullName, format, cancellationToken).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Report written to {Markup.Escape(reportFile.FullName)}[/]");
        }
    }
}
