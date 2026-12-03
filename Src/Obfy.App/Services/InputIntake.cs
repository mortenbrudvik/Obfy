using Microsoft.Extensions.Logging;
using Obfy.App.Features.Settings;
using Obfy.App.Models;
using Obfy.App.Sessions;

namespace Obfy.App.Services;

/// <summary>
/// Where paths that arrive from outside (a native drop, the file picker, the command line) go. It is the one place that
/// knows two sessions are involved: the files go to <see cref="InputSession"/>, and a configuration among them is loaded
/// into <see cref="ProtectionSession"/>. A singleton; the sessions do not know each other.
/// </summary>
public sealed class InputIntake(InputSession input, ProtectionSession protection, RunCoordinator run, ILogger<InputIntake> logger)
{
    /// <summary>
    /// Adds the files among <paramref name="paths"/> to the list and loads the first <c>.json</c> as the configuration.
    /// Further configurations are named in a notice and not loaded. A configuration that cannot be read is a notice, not an
    /// exception.
    /// <para>
    /// While a run goes nothing is added and no configuration is loaded: a native drop has no page caller to answer, so the
    /// refusal is a notice the page shows.
    /// </para>
    /// </summary>
    public Task AddPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        AddPathsCoreAsync(paths, throwIfRunning: false, cancellationToken);

    internal Task AddPickedPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        AddPathsCoreAsync(paths, throwIfRunning: true, cancellationToken);

    private async Task AddPathsCoreAsync(IReadOnlyList<string> paths, bool throwIfRunning, CancellationToken cancellationToken)
    {
        if (throwIfRunning)
        {
            run.EnsureNotRunning();
        }
        else if (run.IsRunning)
        {
            logger.LogDebug("Refused {Count} path(s): a run is in progress", paths.Count);
            input.Notify(NoticeLevel.Warning, "Run in progress", RunCoordinator.InputBlockedMessage);
            return;
        }

        logger.LogDebug("Adding {Count} path(s)", paths.Count);
        var prepared = input.PreparePaths(paths);
        AddPathsResult result;
        try
        {
            result = run.WhileIdle(() => input.CommitPreparedPaths(prepared));
        }
        catch (ObfyApiException ex) when (!throwIfRunning && ex.Code == "run.blocked")
        {
            logger.LogDebug("Refused {Count} path(s): a run is in progress", paths.Count);
            input.Notify(NoticeLevel.Warning, "Run in progress", RunCoordinator.InputBlockedMessage);
            return;
        }

        await LoadConfigAsync(result.ConfigPath, throwIfRunning, publish: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the process-start arguments quietly before the shell mounts: the page fetches the initial snapshots when
    /// it loads. Solution/project expansion and output probing run off the calling thread.
    /// </summary>
    public async Task ApplyStartupAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        var parsed = StartupArguments.Parse(args);
        var (prepared, preparedOutput, outputError) = await Task.Run(() =>
        {
            var preparedPaths = input.PreparePaths(parsed.Files);
            InputSession.PreparedOutputFolder? folder = null;
            string? error = null;
            if (!string.IsNullOrWhiteSpace(parsed.OutputDirectory))
            {
                try
                {
                    folder = input.PrepareOutputFolder(parsed.OutputDirectory);
                }
                catch (ObfyApiException ex)
                {
                    error = ex.Message;
                }
            }

            return (preparedPaths, folder, error);
        }, cancellationToken).ConfigureAwait(false);

        var result = input.CommitStartup(prepared, preparedOutput, outputError);
        await LoadConfigAsync(result.ConfigPath, throwIfRunning: false, publish: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task LoadConfigAsync(string? path, bool throwIfRunning, bool publish, CancellationToken cancellationToken)
    {
        if (path is null)
            return;

        ConfigLoadResult loaded;
        try
        {
            loaded = await ConfigFile.LoadWithUnknownKeysAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (ObfyApiException ex)
        {
            logger.LogWarning("Could not load a configuration ({Code})", ex.Code);
            input.ReplaceNoticeWithPrefix(
                ConfigFile.ConfigLoadErrorNoticePrefix,
                NoticeLevel.Error,
                ConfigFile.ConfigLoadErrorNoticePrefix,
                ex.Message,
                publish,
                ConfigFile.ConfigLoadErrorNoticeCode);
            return;
        }

        try
        {
            run.WhileIdle(() =>
            {
                if (protection.ApplyOrStageConfigDrop(loaded.Settings, path, loaded.UnknownKeys, publish))
                {
                    OpenConfigRequestHandler.ClearConfigLoadErrorNotice(input, publish);
                    OpenConfigRequestHandler.ApplyUnknownKeysNotice(input, loaded.UnknownKeys, publish);
                }
            });
        }
        catch (ObfyApiException ex) when (!throwIfRunning && ex.Code == "run.blocked")
        {
            logger.LogDebug("Refused loading dropped configuration: a run is in progress");
            if (publish)
                input.Notify(NoticeLevel.Warning, "Run in progress", RunCoordinator.InputBlockedMessage);
        }
    }
}
