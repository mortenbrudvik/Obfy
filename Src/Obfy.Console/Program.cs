using System.CommandLine;
using Logging.Core.Configuration;
using Obfy.Core.Models;

namespace Obfy.Console;

public class Program
{
    internal const int ExitCodeCancelled = 130;

    /// <summary>
    /// Tests replace this when they need to simulate redirected stdin without blocking on a prompt.
    /// </summary>
    internal static Func<bool> IsWizardInteractive
    {
        get => CliCommandBuilder.IsWizardInteractive;
        set => CliCommandBuilder.IsWizardInteractive = value;
    }

    /// <summary>
    /// Creates the root command with all options and subcommands.
    /// Exposed for testing purposes.
    /// </summary>
    internal static RootCommand CreateRootCommand() => CliCommandBuilder.CreateRootCommand();

    public static async Task<int> Main(string[] args)
    {
        UnhandledExceptionEventHandler unhandledHandler = (_, e) =>
        {
            var text = e.ExceptionObject is Exception ex ? ex.ToString() : e.ExceptionObject?.ToString();
            System.Console.Error.WriteLine($"Unhandled exception: {text}");
            LoggingConfiguration.Shutdown();
        };
        EventHandler<UnobservedTaskExceptionEventArgs> unobservedHandler = (_, e) =>
        {
            System.Console.Error.WriteLine($"Unobserved task exception: {e.Exception}");
            LoggingConfiguration.Flush();
            Environment.ExitCode = 1;
            e.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += unhandledHandler;
        TaskScheduler.UnobservedTaskException += unobservedHandler;

        using var cts = new CancellationTokenSource();
        var cancelRequested = 0;
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            // First Ctrl+C cancels cleanly through OperationCanceledException; a second lets the OS terminate immediately.
            if (Interlocked.Exchange(ref cancelRequested, 1) == 0)
            {
                e.Cancel = true;
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Main finished and disposed cts while the CancelKeyPress callback was running.
                }
            }
        };

        System.Console.CancelKeyPress += cancelHandler;
        try
        {
            var rootCommand = CreateRootCommand();
            var configuration = new InvocationConfiguration { ProcessTerminationTimeout = null };
            return await rootCommand.Parse(args).InvokeAsync(configuration, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            System.Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.UnhandledException -= unhandledHandler;
            TaskScheduler.UnobservedTaskException -= unobservedHandler;
            LoggingConfiguration.Shutdown();
        }
    }

    internal static bool IsSolutionOrProject(string path) => CliOutputPlanner.IsSolutionOrProject(path);

    internal static bool ShouldUseLooseClosedSet(IReadOnlyList<FileInfo> inputs) =>
        CliOutputPlanner.ShouldUseLooseClosedSet(inputs);

    internal static Task<ObfySettings> BuildSettingsAsync(
        FileInfo? configFile,
        string level,
        bool stringEncrypt,
        bool controlFlow,
        bool rename,
        bool antiDebug,
        bool stripMetadata,
        bool encryptResources,
        bool preservePublic,
        bool antiTamper = false,
        bool antiDecompiler = false,
        bool noStringEncrypt = false,
        bool noRename = false,
        bool antiDump = false,
        bool referenceProxy = false,
        bool encryptConstants = false,
        bool noControlFlow = false,
        bool encryptMethods = false,
        bool proxyExternal = false,
        string? watermarkId = null,
        bool virtualize = false,
        bool incremental = false,
        Action<string>? onWarning = null,
        CancellationToken cancellationToken = default) =>
        CliSettingsLoader.BuildSettingsAsync(
            configFile, level, stringEncrypt, controlFlow, rename, antiDebug,
            stripMetadata, encryptResources, preservePublic, antiTamper, antiDecompiler,
            noStringEncrypt, noRename, antiDump, referenceProxy, encryptConstants,
            noControlFlow, encryptMethods, proxyExternal, watermarkId, virtualize,
            incremental, onWarning, cancellationToken);

    internal static string FormatLibraryMode(
        bool included,
        bool hintPreservePublic,
        bool forcePreservePublic,
        bool extraUnknownUntilLoad = false) =>
        CliConsoleRenderer.FormatLibraryMode(included, hintPreservePublic, forcePreservePublic, extraUnknownUntilLoad);

    internal static IReadOnlyList<string> PlanStandardOutputs(
        FileInfo[] inputs, DirectoryInfo? output, ObfySettings settings) =>
        CliOutputPlanner.PlanStandardOutputs(inputs, output, settings);

    internal static IReadOnlyList<string> PlanClosedSetOutputs(
        IReadOnlyList<string> assemblyPaths, string outputDirectory, bool merged, ObfySettings settings) =>
        CliOutputPlanner.PlanClosedSetOutputs(assemblyPaths, outputDirectory, merged, settings);
}
