using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Obfy.VisualStudio.Services;

namespace Obfy.VisualStudio.Commands;

/// <summary>Runs <c>obfy</c> on the currently open Visual Studio solution.</summary>
[VisualStudioContribution]
internal sealed class ObfuscateSolutionCommand(IObfyCliRunner cliRunner) : ObfyCommandBase(cliRunner)
{
    public override CommandConfiguration CommandConfiguration =>
        new("%Obfy.VisualStudio.ObfuscateSolutionCommand.DisplayName%")
        {
            Icon = new(ImageMoniker.KnownValues.Lock, IconSettings.IconAndText),
            EnabledWhen = ActivationConstraint.SolutionState(SolutionState.FullyLoaded)
        };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        RunCliAgainstActiveSolutionAsync(
            static (sln, cfg) => ObfyCliArguments.BuildObfuscate(sln, cfg),
            "Obfuscate Solution",
            cancellationToken);
}
