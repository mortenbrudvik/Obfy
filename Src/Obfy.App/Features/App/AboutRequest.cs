using System.Runtime.InteropServices;
using Mediator;

namespace Obfy.App.Features.App;

/// <summary>Asks for the version and environment shown in the About panel (<c>app.about</c>).</summary>
public record AboutRequest : IRequest<AboutInfo>;

/// <summary>What <c>app.about</c> answers with: the product version, the .NET runtime and the operating system.</summary>
public record AboutInfo(string Version, string Runtime, string Os);

/// <summary>Answers with the product version and descriptions of the running .NET runtime and operating system.</summary>
public class AboutRequestHandler : IRequestHandler<AboutRequest, AboutInfo>
{
    public ValueTask<AboutInfo> Handle(AboutRequest request, CancellationToken cancellationToken) =>
        new(new AboutInfo(
            ProductVersion.Current,
            RuntimeInformation.FrameworkDescription,
            $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})"));
}
