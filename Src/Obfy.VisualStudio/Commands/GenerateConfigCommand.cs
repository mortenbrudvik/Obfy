using System.Text;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Shell;
using Obfy.VisualStudio.Services;

namespace Obfy.VisualStudio.Commands;

/// <summary>Creates a starter schema-linked <c>obfy.json</c> alongside the currently open solution.</summary>
[VisualStudioContribution]
internal sealed class GenerateConfigCommand(IObfyCliRunner cliRunner) : ObfyCommandBase(cliRunner)
{
    public override CommandConfiguration CommandConfiguration =>
        new("%Obfy.VisualStudio.GenerateConfigCommand.DisplayName%")
        {
            Icon = new(ImageMoniker.KnownValues.Settings, IconSettings.IconAndText),
            EnabledWhen = ActivationConstraint.SolutionState(SolutionState.FullyLoaded)
        };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        var output = await TryGetOutputChannelAsync(cancellationToken).ConfigureAwait(false);
        var solutionPath = await TryGetActiveSolutionPathAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(solutionPath))
        {
            await Extensibility.Shell()
                .ShowPromptAsync("Open a .NET solution before generating obfy.json.", PromptOptions.OK, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var dir = Path.GetDirectoryName(solutionPath);
        if (string.IsNullOrWhiteSpace(dir))
            return;

        var configPath = Path.Combine(dir, "obfy.json");
        if (File.Exists(configPath))
        {
            if (output is not null)
                await output.WriteLineAsync($"[Obfy] Configuration already exists at {configPath}.").ConfigureAwait(false);
            return;
        }

        await File.WriteAllTextAsync(configPath, ObfyStarterConfig.DefaultJson, Encoding.UTF8, cancellationToken)
            .ConfigureAwait(false);

        if (output is not null)
            await output.WriteLineAsync($"[Obfy] Created starter configuration at {configPath}.").ConfigureAwait(false);
    }
}
