using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Obfy.VisualStudio.Commands;

namespace Obfy.VisualStudio;

/// <summary>
/// Contributes the <b>Tools &rarr; Obfy</b> submenu grouping all Obfy commands.
/// </summary>
internal static class ObfyMenuConfiguration
{
    [VisualStudioContribution]
    public static MenuConfiguration ObfyToolsMenu => new("%Obfy.VisualStudio.Menu.DisplayName%")
    {
        Placements = [CommandPlacement.KnownPlacements.ToolsMenu],
        Children =
        [
            MenuChild.Command<ObfuscateSolutionCommand>(),
            MenuChild.Command<ObfuscateReproducibleCommand>(),
            MenuChild.Separator,
            MenuChild.Command<AnalyzeReflectionRisksCommand>(),
            MenuChild.Command<GenerateConfigCommand>()
        ]
    };
}
