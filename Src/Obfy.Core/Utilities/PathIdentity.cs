using System.Security;

namespace Obfy.Core.Utilities;

/// <summary>
/// Whether two paths name the same file. Full paths, so a <c>..</c> segment, a different case on Windows or the
/// <c>\\?\</c> and <c>\\?\UNC\</c> prefixes do not hide it, and a symbolic link or a junction, in the file's name or in
/// any folder above it, is followed (<see cref="FileSystemInfo.ResolveLinkTarget"/>), the way the desktop app's
/// output-collision check does. <see cref="Path.GetFullPath(string)"/> expands the 8.3 short name of an existing file on
/// Windows, so that spelling is covered too. Not covered: hard links, and a drive or share that aliases another path
/// (<c>subst</c>, a mapped drive, an admin share such as <c>\\localhost\c$</c>); none of them can be told apart without
/// native calls.
/// The incremental cache uses this to spot a run whose output replaces its input, and the CLI to refuse a <c>--map</c> or
/// <c>--report</c> path that would replace a file the run needs. It is not the guard that keeps a stale cache from vouching
/// for an unprotected file: the fingerprint of the output is (<see cref="FileFingerprint"/>).
/// Never throws, and never recurses with the length of a path: whatever the file system refuses is left as the text
/// said, and a path of more than <see cref="MaxComponents"/> components is compared as text.
/// </summary>
public static class PathIdentity
{
    private const int MaxLinkDepth = 16;

    /// <summary>
    /// More components than any real path has (the OS refuses paths of about 32,000 characters, and a deep tree is a few
    /// dozen folders). Walking one costs a file-system read per component, so a longer path is not walked.
    /// </summary>
    internal const int MaxComponents = 1024;

    /// <summary>True when <paramref name="a"/> and <paramref name="b"/> lead to the same file.</summary>
    public static bool SameFile(string a, string b) => SameResolved(Resolve(a), Resolve(b));

    /// <summary>
    /// True when two results of <see cref="Resolve"/> are the same file: compared as text, ignoring case on Windows. A caller
    /// that compares one path with many resolves each path once and compares the results with this, instead of paying for
    /// <see cref="SameFile"/>'s two file-system walks per comparison.
    /// </summary>
    public static bool SameResolved(string resolvedA, string resolvedB) =>
        string.Equals(
            resolvedA, resolvedB, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>One spelling of the file a path names: absolute, no trailing separator, links followed. Never throws.</summary>
    public static string Resolve(string path)
    {
        var depth = 0;
        return ResolveFull(Normalize(path), ref depth);
    }

    /// <summary>
    /// Walks a full path from its root, one component at a time, and replaces each prefix that is a link by the place it
    /// leads to. A loop, not recursion, so the length of the path cannot overflow the stack.
    /// </summary>
    private static string ResolveFull(string full, ref int depth)
    {
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
            return full;

        var components = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (components.Length > MaxComponents)
            return full;

        var current = root;
        foreach (var component in components)
            current = ResolveEntry(Path.Combine(current, component), ref depth);

        return current;
    }

    /// <summary>
    /// An entry whose parent is already resolved: if it is a link, the place it leads to, with that place's own folders
    /// resolved. Recursion here follows links, which <see cref="MaxLinkDepth"/> bounds, never the length of a path.
    /// </summary>
    private static string ResolveEntry(string path, ref int depth)
    {
        if (depth >= MaxLinkDepth || ResolveLinkTarget(path) is not { } target)
            return path;

        depth++;
        var resolved = ResolveFull(Normalize(target.FullName), ref depth);
        depth--;
        return resolved;
    }

    /// <summary>
    /// Resolves the final link target when <paramref name="path"/> is a symbolic link or junction, or returns
    /// <see langword="null"/> when it is not a link, is missing, or cannot be queried. Never throws.
    /// </summary>
    public static FileSystemInfo? ResolveLinkTarget(string path)
    {
        try
        {
            // One attribute read tells a plain file or folder (nearly always) from a link; a missing entry reads as -1.
            var attributes = new FileInfo(path).Attributes;
            if ((int)attributes == -1 || !attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;

            FileSystemInfo info = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.ResolveLinkTarget(returnFinalTarget: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="path"/> names an NTFS alternate data stream on Windows (a colon after the drive or
    /// share). Elsewhere, a colon is an ordinary file-name character and this returns <see langword="false"/>. Never throws.
    /// </summary>
    public static bool HasAlternateDataStream(string? path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return false;

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is PathTooLongException or IOException or ArgumentException or NotSupportedException or SecurityException)
        {
            full = path;
        }

        var root = Path.GetPathRoot(full) ?? string.Empty;
        return full.AsSpan(root.Length).Contains(':');
    }

    /// <summary>
    /// Returns an absolute, normalized path with <c>\\?\</c> and <c>\\?\UNC\</c> prefixes stripped and trailing
    /// separators trimmed. Never throws.
    /// </summary>
    public static string Normalize(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            full = path;
        }

        // \\?\UNC\server\share\x and \\server\share\x name the same file, and so do \\?\C:\x and C:\x.
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            full = @"\\" + full[8..];
        else if (full.StartsWith(@"\\?\", StringComparison.Ordinal) && full.Length > 6 && full[5] == ':')
            full = full[4..];

        return Path.TrimEndingDirectorySeparator(full);
    }
}
