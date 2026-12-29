using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Obfy.VisualStudio.Services;

namespace Obfy.VisualStudio.Commands;

/// <summary>Runs <c>obfy --reproducible</c> on the active solution for deterministic CI-parity builds.</summary>
[VisualStudioContribution]
internal sealed class ObfuscateReproducibleCommand(IObfyCliRunner cliRunner) : ObfyCommandBase(cliRunner)
{
    public override CommandConfiguration CommandConfiguration =>
        new("%Obfy.VisualStudio.ObfuscateReproducibleCommand.DisplayName%")
        {
            Icon = new(ImageMoniker.KnownValues.Checkmark, IconSettings.IconAndText),
            EnabledWhen = ActivationConstraint.SolutionState(SolutionState.FullyLoaded)
        };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        RunCliAgainstActiveSolutionAsync(
            static (sln, cfg) => ObfyCliArguments.BuildObfuscate(sln, cfg, reproducible: true),
            "Obfuscate Solution (Reproducible)",
            cancellationToken);
}
