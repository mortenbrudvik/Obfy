using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.Extensibility;
using Obfy.VisualStudio.Services;

namespace Obfy.VisualStudio;

/// <summary>
/// Out-of-process <c>VisualStudio.Extensibility</c> entrypoint for Visual Studio 2022 (17.14+) and Visual Studio 2026.
/// </summary>
[VisualStudioContribution]
public sealed class ObfyExtensionEntrypoint : Extension
{
    public const string ExtensionId = "Obfy.VisualStudio.9b3f8c2e-5d1a-4f7c-8e2b-6a1d0c4e9f21";

    public override ExtensionConfiguration ExtensionConfiguration => new()
    {
        Metadata = new(
            id: ExtensionId,
            version: ExtensionAssemblyVersion,
            publisherName: "Obfy Contributors",
            displayName: "Obfy .NET Obfuscator",
            description: "Protect .NET solutions and projects directly from Visual Studio with Obfy: obfuscate solutions, run deterministic reproducible builds, analyze pre-flight reflection risks, and scaffold obfy.json configs.")
        {
            MoreInfo = "https://github.com/mortenbrudvik/Obfy",
            Tags = ["obfuscator", "security", "dotnet", "virtualization", "rasp", "obfy"],
            License = "LICENSE"
        }
    };

    protected override void InitializeServices(IServiceCollection serviceCollection)
    {
        base.InitializeServices(serviceCollection);
        serviceCollection.AddSingleton<IObfyCliRunner, ObfyCliRunner>();
    }
}
