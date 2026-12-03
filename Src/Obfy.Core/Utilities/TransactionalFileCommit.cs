namespace Obfy.Core.Utilities;

/// <summary>
/// Commits a batch of staged files to their final destinations with backup and rollback.
/// Existing destinations are backed up to sibling <c>.obfyprev</c> files before any target
/// is replaced; if any placement fails or is cancelled, newly created files are deleted and
/// replaced targets are restored.
/// </summary>
internal static class TransactionalFileCommit
{
    internal sealed class CommitException : IOException
    {
        public CommitException(string message, Exception innerException, IReadOnlyList<string> restoreErrors)
            : base(message, innerException)
        {
            RestoreErrors = restoreErrors;
        }

        public IReadOnlyList<string> RestoreErrors { get; }
    }

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static void Commit(
        IReadOnlyList<(string Source, string Destination)> files,
        Action<Exception>? onRestoreError = null,
        Action<Exception>? onBackupDeleteError = null,
        CancellationToken cancellationToken = default)
    {
        var stashes = new List<(string Dest, string Backup)>(files.Count);
        var touched = new HashSet<string>(PathComparer);
        var placed = new List<string>(files.Count);

        try
        {
            foreach (var (source, destination) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PlaceFile(source, destination, stashes, touched, placed);
            }
        }
        catch (OperationCanceledException)
        {
            RestoreCommit(placed, stashes, onRestoreError, onBackupDeleteError);
            throw;
        }
        catch (Exception ex)
        {
            var restoreErrors = RestoreCommit(placed, stashes, onRestoreError, onBackupDeleteError);
            var message = $"Failed to save output: {ex.Message}";
            if (restoreErrors.Count > 0)
            {
                message += ". Restore also failed; backups left as *.obfyprev: "
                    + string.Join("; ", restoreErrors);
            }

            throw new CommitException(message, ex, restoreErrors);
        }

        foreach (var (_, backup) in stashes)
            DeleteFile(backup, onBackupDeleteError);
    }

    private static void PlaceFile(
        string source,
        string destination,
        List<(string Dest, string Backup)> stashes,
        HashSet<string> touched,
        List<string> placed)
    {
        var fullDest = Path.GetFullPath(destination);
        var destDir = Path.GetDirectoryName(fullDest) ?? string.Empty;
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        var firstTouch = touched.Add(fullDest);
        var destExisted = File.Exists(fullDest);
        if (firstTouch && destExisted)
        {
            var backup = Path.Combine(
                destDir,
                $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.obfyprev");
            try
            {
                File.Copy(fullDest, backup, overwrite: true);
                var attrs = File.GetAttributes(backup);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(backup, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
                // A half-written backup must not be left behind, and must never be restored over the output.
                try
                {
                    if (File.Exists(backup))
                        File.Delete(backup);
                }
                catch (Exception)
                {
                    // Best effort: the original failure is the one to report.
                }

                throw;
            }

            stashes.Add((fullDest, backup));
        }

        var stageInDestDir = Path.Combine(
            destDir,
            $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.obfycommit");
        try
        {
            File.Copy(source, stageInDestDir, overwrite: true);
            if (destExisted && OperatingSystem.IsWindows())
                File.Replace(stageInDestDir, fullDest, destinationBackupFileName: null);
            else
                File.Move(stageInDestDir, fullDest, overwrite: true);

            placed.Add(fullDest);
        }
        finally
        {
            try
            {
                if (File.Exists(stageInDestDir))
                    File.Delete(stageInDestDir);
            }
            catch (Exception)
            {
                // Best effort cleanup of temporary commit file.
            }
        }
    }

    private static List<string> RestoreCommit(
        List<string> placed,
        List<(string Dest, string Backup)> stashes,
        Action<Exception>? onRestoreError,
        Action<Exception>? onBackupDeleteError)
    {
        var errors = new List<string>();
        var placedSet = new HashSet<string>(placed, PathComparer);
        var stashedDests = new HashSet<string>(stashes.Select(static s => s.Dest), PathComparer);
        var deletedNew = new HashSet<string>(PathComparer);

        for (var i = placed.Count - 1; i >= 0; i--)
        {
            var path = placed[i];
            if (stashedDests.Contains(path) || !deletedNew.Add(path))
                continue;

            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                onRestoreError?.Invoke(ex);
                errors.Add($"{path}: {ex.Message}");
            }
        }

        for (var i = stashes.Count - 1; i >= 0; i--)
        {
            var (dest, backup) = stashes[i];
            if (!placedSet.Contains(dest))
            {
                DeleteFile(backup, onBackupDeleteError);
                continue;
            }

            try
            {
                if (File.Exists(backup))
                {
                    File.Copy(backup, dest, overwrite: true);
                    // Restored: the backup has done its job. A backup that could not be restored stays for the user.
                    DeleteFile(backup, onBackupDeleteError);
                }
            }
            catch (Exception ex)
            {
                onRestoreError?.Invoke(ex);
                errors.Add($"{dest} (backup: {backup}): {ex.Message}");
            }
        }

        return errors;
    }

    private static void DeleteFile(string path, Action<Exception>? onError)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
    }
}
