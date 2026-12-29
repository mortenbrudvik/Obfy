using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Documents;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.ProjectSystem.Query;
using Obfy.VisualStudio.Services;

namespace Obfy.VisualStudio.Commands;

/// <summary>
/// Shared base for Obfy Visual Studio commands: resolves the active solution path, locates <c>obfy</c>,
/// and streams live output to the dedicated <b>Obfy</b> Output Window channel.
/// </summary>
internal abstract class ObfyCommandBase(IObfyCliRunner cliRunner) : Command
{
    private const string OutputChannelName = "Obfy";

    protected IObfyCliRunner CliRunner { get; } = cliRunner;

    protected async Task<string?> TryGetActiveSolutionPathAsync(CancellationToken cancellationToken)
    {
        var solutions = await Extensibility.Workspaces()
            .QuerySolutionAsync(s => s.With(x => x.Path), cancellationToken)
            .ConfigureAwait(false);

        return solutions.FirstOrDefault()?.Path;
    }

    protected async Task<OutputChannel?> TryGetOutputChannelAsync(CancellationToken cancellationToken)
    {
        return await Extensibility.Views().Output
            .CreateOutputChannelAsync(OutputChannelName, cancellationToken)
            .ConfigureAwait(false);
    }

    protected async Task RunCliAgainstActiveSolutionAsync(
        Func<string, string?, IReadOnlyList<string>> buildArgs,
        string actionTitle,
        CancellationToken cancellationToken)
    {
        var output = await TryGetOutputChannelAsync(cancellationToken).ConfigureAwait(false);
        var solutionPath = await TryGetActiveSolutionPathAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(solutionPath))
        {
            await Extensibility.Shell()
                .ShowPromptAsync("Open a .NET solution before running Obfy.", PromptOptions.OK, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var cliPath = ObfyCliLocator.Resolve();
        if (cliPath is null)
        {
            const string installMsg =
                "Obfy CLI was not found. Install it with 'dotnet tool install --global Obfy' or set OBFY_CLI_PATH.";
            if (output is not null)
                await output.WriteLineAsync($"[Obfy] {installMsg}").ConfigureAwait(false);

            await Extensibility.Shell()
                .ShowPromptAsync(installMsg, PromptOptions.OK, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var configPath = ObfyConfigDiscovery.FindConfigFile(solutionPath);
        var args = buildArgs(solutionPath, configPath);
        var workDir = Path.GetDirectoryName(solutionPath);

        if (output is not null)
        {
            await output.WriteLineAsync($"[Obfy] {actionTitle}: {Path.GetFileName(solutionPath)}").ConfigureAwait(false);
            await output.WriteLineAsync($"[Obfy] CLI: {cliPath}").ConfigureAwait(false);
            if (configPath is not null)
                await output.WriteLineAsync($"[Obfy] Config: {configPath}").ConfigureAwait(false);
        }

        var result = await CliRunner.RunAsync(
            cliPath,
            args,
            workDir,
            line => _ = output?.WriteLineAsync(line),
            cancellationToken).ConfigureAwait(false);

        if (output is not null)
        {
            var status = result.Succeeded ? "succeeded" : $"failed (exit code {result.ExitCode})";
            await output.WriteLineAsync(
                $"[Obfy] {actionTitle} {status} in {result.Elapsed.TotalSeconds:F1}s.").ConfigureAwait(false);
        }
    }
}
