using Mediator;
using Obfy.App.Models;
using Obfy.App.Services;
using Obfy.App.Sessions;

namespace Obfy.App.Features.Output;

/// <summary>
/// Asks for the symbol-map file through the native save dialog (<c>output.pickSymbolMap</c>). Cancelling changes nothing.
/// The path can only be set while the map is on, as with <c>output.setSymbolMap</c>. Refused with <c>run.blocked</c> while a
/// run goes, before the dialog opens. Answers with the snapshot.
/// </summary>
public record PickSymbolMapRequest : IRequest<InputSnapshot>;

public class PickSymbolMapRequestHandler(InputSession session, IFileDialogs dialogs, RunCoordinator run)
    : IRequestHandler<PickSymbolMapRequest, InputSnapshot>
{
    public async ValueTask<InputSnapshot> Handle(PickSymbolMapRequest request, CancellationToken cancellationToken)
    {
        run.EnsureNotRunning();
        session.EnsureSymbolMapEnabled();
        var defaultPath = session.ResolveSymbolMapPath();
        var path = await dialogs.PickSaveAsync("Save symbol map", "JSON files (*.json)|*.json|All files (*.*)|*.*", defaultPath)
            .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(path))
            run.WhileIdle(() => session.SetSymbolMapPath(path));

        return session.GetSnapshot();
    }
}
