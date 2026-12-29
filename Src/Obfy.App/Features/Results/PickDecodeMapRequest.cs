using Mediator;
using Obfy.App.Services;

namespace Obfy.App.Features.Results;

/// <summary>
/// Opens a file picker to choose a saved Obfy symbol map JSON file for stack-trace decoding (<c>results.pickDecodeMap</c>).
/// </summary>
public record PickDecodeMapRequest() : IRequest<PickDecodeMapResponse>;

public sealed record PickDecodeMapResponse(bool Picked, string? Path);

public sealed class PickDecodeMapRequestHandler(IFileDialogs dialogs) : IRequestHandler<PickDecodeMapRequest, PickDecodeMapResponse>
{
    private const string Filter = "Symbol maps (*.json)|*.json|All files (*.*)|*.*";

    public async ValueTask<PickDecodeMapResponse> Handle(PickDecodeMapRequest request, CancellationToken cancellationToken)
    {
        var picked = await dialogs.PickFilesAsync("Choose a symbol map", Filter, multi: false).ConfigureAwait(false);
        var path = picked.FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p));
        return path is null
            ? new PickDecodeMapResponse(false, null)
            : new PickDecodeMapResponse(true, path);
    }
}
