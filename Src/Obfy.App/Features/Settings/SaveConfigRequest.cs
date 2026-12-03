using Mediator;
using Obfy.App.Models;
using Obfy.App.Services;
using Obfy.App.Sessions;

namespace Obfy.App.Features.Settings;

/// <summary>
/// Writes the settings to a configuration file (<c>settings.saveConfig</c>). Saves over the file the settings came from or
/// were last saved to; with <paramref name="SaveAs"/>, or when there is none, asks through the native picker. Cancelling
/// saves nothing. Answers with the snapshot.
/// </summary>
public record SaveConfigRequest(bool SaveAs = false) : IRequest<SettingsSnapshot>;

public class SaveConfigRequestHandler(ProtectionSession session, IFileDialogs dialogs) : IRequestHandler<SaveConfigRequest, SettingsSnapshot>
{
    public async ValueTask<SettingsSnapshot> Handle(SaveConfigRequest request, CancellationToken cancellationToken)
    {
        var path = request.SaveAs ? null : session.ConfigPath;
        path ??= await dialogs.PickSaveAsync(
            "Save Configuration", ConfigFile.DialogFilter,
            session.ConfigPath is { } current ? Path.GetFileName(current) : "obfy.json").ConfigureAwait(false);

        if (!string.IsNullOrEmpty(path))
        {
            // Over the file the settings came from (or were last saved to), what the typed settings do not hold is kept.
            var preserve = string.Equals(path, session.ConfigPath, StringComparison.OrdinalIgnoreCase);
            var (settings, expectedRevision) = session.CaptureSettings();
            await ConfigFile.SaveAsync(settings, path, cancellationToken, preserve).ConfigureAwait(false);
            session.MarkSaved(path, expectedRevision);
        }

        return session.GetSnapshot();
    }
}
