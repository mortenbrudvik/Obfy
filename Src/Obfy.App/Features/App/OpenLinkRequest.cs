using Mediator;
using Obfy.App.Services;

namespace Obfy.App.Features.App;

/// <summary>
/// Opens an allowlisted external link in the default browser (<c>app.openLink</c>). <paramref name="LinkId"/> is an id from
/// <see cref="AboutLinks.Links"/>; an unknown one is refused. The page never supplies an address.
/// </summary>
public record OpenLinkRequest(string LinkId) : IRequest<Unit>;

public class OpenLinkRequestHandler(IShellLauncher shell) : IRequestHandler<OpenLinkRequest, Unit>
{
    public ValueTask<Unit> Handle(OpenLinkRequest request, CancellationToken cancellationToken)
    {
        var url = AboutLinks.Resolve(request.LinkId);
        if (url is null)
            // The id is never echoed back; only an allowlisted link is opened.
            throw new ObfyApiException("app.openLinkUnknown", "That link is not available.");

        try
        {
            shell.OpenUrl(url);
        }
        catch (IOException)
        {
            // The cause stays out of the reply; the address is public.
            throw new ObfyApiException("app.openLinkFailed", "The link could not be opened in your browser.");
        }

        return Unit.ValueTask;
    }
}
