using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

public class TransactionalFileCommitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"obfy-commit-tests-{Guid.NewGuid():N}");

    public TransactionalFileCommitTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors on locked test files.
        }
    }

    [Fact]
    public void Commit_DuplicateDestinations_StashesOnlyOnFirstTouchAndRestoresOriginalOnFailure()
    {
        var src1 = Path.Combine(_dir, "src1.bin");
        var src2 = Path.Combine(_dir, "src2.bin");
        var dest = Path.Combine(_dir, "dest.bin");
        var missing = Path.Combine(_dir, "does-not-exist.bin");
        var secondDest = Path.Combine(_dir, "second.bin");

        File.WriteAllText(dest, "original");
        File.WriteAllText(src1, "intermediate");
        File.WriteAllText(src2, "second-write");

        Should.Throw<TransactionalFileCommit.CommitException>(() =>
            TransactionalFileCommit.Commit(
            [
                (src1, dest),
                (src2, dest),
                (missing, secondDest)
            ]));

        File.ReadAllText(dest).ShouldBe("original");
        File.Exists(secondDest).ShouldBeFalse();
        Directory.GetFiles(_dir, "*.obfyprev").ShouldBeEmpty();
    }

    [Fact]
    public void Commit_FailureDeletingNewlyCreatedFileDuringRollback_ReportsRestoreError()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var src1 = Path.Combine(_dir, "src1.bin");
        var missing = Path.Combine(_dir, "missing.bin");
        var newDest = Path.Combine(_dir, "new-dest.bin");
        var secondDest = Path.Combine(_dir, "second.bin");

        File.WriteAllText(src1, "created");

        var restoreErrorsReported = new List<Exception>();

        // On Windows, File.Copy preserves ReadOnly on the destination so File.Delete throws UnauthorizedAccessException during rollback.
        File.SetAttributes(src1, FileAttributes.ReadOnly);

        try
        {
            var ex = Should.Throw<TransactionalFileCommit.CommitException>(() =>
                TransactionalFileCommit.Commit(
                    [(src1, newDest), (missing, secondDest)],
                    onRestoreError: err => restoreErrorsReported.Add(err)));

            ex.RestoreErrors.ShouldNotBeEmpty();
            ex.RestoreErrors.ShouldContain(e => e.Contains("new-dest.bin", StringComparison.OrdinalIgnoreCase));
            restoreErrorsReported.ShouldNotBeEmpty();
        }
        finally
        {
            if (File.Exists(src1))
                File.SetAttributes(src1, FileAttributes.Normal);
            if (File.Exists(newDest))
                File.SetAttributes(newDest, FileAttributes.Normal);
        }
    }
}
