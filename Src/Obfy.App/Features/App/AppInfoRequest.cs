using Mediator;

namespace Obfy.App.Features.App;

/// <summary>Asks for facts about the running application (<c>app.info</c>).</summary>
public record AppInfoRequest : IRequest<AppInfo>;

/// <summary>What <c>app.info</c> answers with.</summary>
public record AppInfo(string Version);

/// <summary>Answers with the informational version of the Obfy engine, without the build metadata after <c>+</c>.</summary>
public class AppInfoRequestHandler : IRequestHandler<AppInfoRequest, AppInfo>
{
    public ValueTask<AppInfo> Handle(AppInfoRequest request, CancellationToken cancellationToken) =>
        new(new AppInfo(ProductVersion.Current));
}
