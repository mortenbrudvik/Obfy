using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Obfy.VisualStudio.Services;

namespace Obfy.VisualStudio.Commands;

/// <summary>Runs <c>obfy analyze</c> on the active solution to surface pre-flight reflection/serialization risks.</summary>
[VisualStudioContribution]
internal sealed class AnalyzeReflectionRisksCommand(IObfyCliRunner cliRunner) : ObfyCommandBase(cliRunner)
{
    public override CommandConfiguration CommandConfiguration =>
        new("%Obfy.VisualStudio.AnalyzeReflectionRisksCommand.DisplayName%")
        {
            Icon = new(ImageMoniker.KnownValues.Search, IconSettings.IconAndText),
            EnabledWhen = ActivationConstraint.SolutionState(SolutionState.FullyLoaded)
        };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        RunCliAgainstActiveSolutionAsync(
            static (sln, cfg) => ObfyCliArguments.BuildAnalyze(sln, cfg),
            "Analyze Reflection Risks",
            cancellationToken);
}
