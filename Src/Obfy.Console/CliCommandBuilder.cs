using System.CommandLine;
using Obfy.Console.Wizard;

namespace Obfy.Console;

/// <summary>
/// Constructs the <see cref="RootCommand"/> and its <c>config</c> subcommands.
/// </summary>
internal static class CliCommandBuilder
{
    /// <summary>
    /// Tests replace this when they need to simulate redirected stdin without blocking on a prompt.
    /// </summary>
    internal static Func<bool> IsWizardInteractive { get; set; } = static () =>
        !System.Console.IsInputRedirected && !System.Console.IsOutputRedirected;

    internal static RootCommand CreateRootCommand()
    {
        var options = CliOptions.Create();

        var rootCommand = new RootCommand("Obfy - C# Obfuscation Tool")
        {
            options.InputArgument,
            options.OutputOption,
            options.ConfigOption,
            options.LevelOption,
            options.StringEncryptOption,
            options.ControlFlowOption,
            options.RenameOption,
            options.AntiDebugOption,
            options.AntiTamperOption,
            options.AntiDecompilerOption,
            options.AntiDumpOption,
            options.ReferenceProxyOption,
            options.ProxyExternalOption,
            options.EncryptMethodsOption,
            options.NoStringEncryptOption,
            options.NoRenameOption,
            options.NoControlFlowOption,
            options.StripMetadataOption,
            options.EncryptResourcesOption,
            options.EncryptConstantsOption,
            options.PreservePublicOption,
            options.MapOption,
            options.ReportOption,
            options.DryRunOption,
            options.VerboseOption,
            options.NoLogoOption,
            options.MergeOption,
            options.InternalizeOption,
            options.WatermarkIdOption,
            options.VirtualizeOption,
            options.NativeVmOption,
            options.PolymorphicHostOption,
            options.IncrementalOption,
            options.PrivatePdbOption,
            options.AnalyzeOption,
            options.RaspDebugCallbackOption,
            options.RaspTamperCallbackOption,
            options.RaspExpirationCallbackOption,
            options.RaspSuppressDefaultOption,
            options.ExpiresOption,
            options.ReproducibleOption,
            options.SeedOption
        };

        rootCommand.Subcommands.Add(CreateConfigCommand());
        rootCommand.Subcommands.Add(CliDecodeTraceHandler.CreateCommand());
        rootCommand.Subcommands.Add(CliAnalyzeHandler.CreateCommand());
        rootCommand.Subcommands.Add(CliLicenseHandler.CreateCommand());
        rootCommand.Subcommands.Add(CliTraceHandler.CreateCommand());
        rootCommand.SetAction((parseResult, cancellationToken) =>
            CliExecutionRunner.HandleRootCommandAsync(parseResult, options, cancellationToken));

        return rootCommand;
    }

    private static Command CreateConfigCommand()
    {
        var configGenerateCommand = new Command("generate", "Generate a default configuration file");
        var configOutputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "Output file path",
            DefaultValueFactory = _ => new FileInfo("obfy.json")
        };
        var configLevelOption = new Option<string>("--level", "-l")
        {
            Description = "Preset level for the configuration",
            DefaultValueFactory = _ => "standard"
        };
        var configForceOption = new Option<bool>("--force", "-f")
        {
            Description = "Overwrite the output file if it already exists"
        };

        configGenerateCommand.Options.Add(configOutputOption);
        configGenerateCommand.Options.Add(configLevelOption);
        configGenerateCommand.Options.Add(configForceOption);

        configGenerateCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var output = parseResult.GetValue(configOutputOption);
            var level = parseResult.GetValue(configLevelOption);
            var force = parseResult.GetValue(configForceOption);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await CliSettingsLoader.GenerateConfigAsync(output!, level!, force, cancellationToken).ConfigureAwait(false);
                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CliConsoleRenderer.WriteCancelled();
                return Program.ExitCodeCancelled;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                CliConsoleRenderer.WriteCliError(parseResult.InvocationConfiguration.Error, ex.Message);
                return 1;
            }
        });

        var wizardCommand = new Command("wizard", "Interactive wizard to create a configuration file");
        var wizardOutputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "Output file path",
            DefaultValueFactory = _ => new FileInfo("obfy.json")
        };
        var quickModeOption = new Option<bool>("--quick", "-q")
        {
            Description = "Quick mode - just select a preset level"
        };

        wizardCommand.Options.Add(wizardOutputOption);
        wizardCommand.Options.Add(quickModeOption);

        wizardCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var output = parseResult.GetValue(wizardOutputOption);
            var quick = parseResult.GetValue(quickModeOption);
            if (cancellationToken.IsCancellationRequested)
            {
                CliConsoleRenderer.WriteCancelled();
                return Program.ExitCodeCancelled;
            }

            if (!IsWizardInteractive())
            {
                CliConsoleRenderer.WriteCliError(
                    parseResult.InvocationConfiguration.Error,
                    "config wizard needs an interactive terminal.");
                return 1;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wizard = new ConfigurationWizard();
                var exitCode = await wizard.RunAsync(output!, quick).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return exitCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CliConsoleRenderer.WriteCancelled();
                return Program.ExitCodeCancelled;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException)
            {
                CliConsoleRenderer.WriteCliError(
                    parseResult.InvocationConfiguration.Error,
                    "config wizard needs an interactive terminal.");
                return 1;
            }
        });

        return new Command("config", "Configuration file operations")
        {
            configGenerateCommand,
            wizardCommand
        };
    }
}
