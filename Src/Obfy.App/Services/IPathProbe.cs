using System.Collections.Concurrent;
using System.Security;

namespace Obfy.App.Services;

/// <summary>
/// Asks the file system whether a path is there. A seam so the session can be tested with a probe that stalls: on a dead
/// network share <see cref="File.Exists(string?)"/> and <see cref="Directory.Exists(string?)"/> can block for a long time.
/// </summary>
public interface IPathProbe
{
    /// <summary>Whether a file is at <paramref name="path"/>. False when it is not, cannot be asked, or does not answer in time.</summary>
    bool FileExists(string path);

    /// <summary>Whether a folder is at <paramref name="path"/>. False when it is not, cannot be asked, or does not answer in time.</summary>
    bool DirectoryExists(string path);

    /// <summary>
    /// Where the file or folder at <paramref name="path"/> leads when it is a symbolic link or a junction (the final target),
    /// or null when it is not a link, is not there, or cannot be read. The output-collision check asks this for every listed
    /// file and every folder above it, so it is the question that touches the disk when a run is checked. The default asks
    /// the real file system, without a time limit.
    /// </summary>
    FileSystemInfo? ResolveLinkTarget(string path) => FileLinks.Resolve(path);
}

/// <summary>The real file system's answer to <see cref="IPathProbe.ResolveLinkTarget"/>.</summary>
internal static class FileLinks
{
    public static FileSystemInfo? Resolve(string path)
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
}

/// <summary>
/// The real file system, with a time limit on <see cref="FileExists"/>, <see cref="DirectoryExists"/>, and
/// <see cref="ResolveLinkTarget"/>: a path that does not answer (an unreachable share) returns its safe fallback instead
/// of holding the caller. Concurrent and repeated probes against a recently timed-out path share the in-flight probe or
/// honor a short cooldown so dead shares do not flood the thread pool.
/// </summary>
public sealed class BoundedPathProbe : IPathProbe
{
    private const int MaxTrackedEntries = 1024;

    private enum ProbeKind
    {
        FileExists,
        DirectoryExists,
        ResolveLinkTarget
    }

    private readonly record struct ProbeKey(ProbeKind Kind, string Path);

    private sealed class ProbeKeyComparer : IEqualityComparer<ProbeKey>
    {
        public static readonly ProbeKeyComparer Instance = new();

        public bool Equals(ProbeKey x, ProbeKey y) =>
            x.Kind == y.Kind && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(ProbeKey obj) =>
            HashCode.Combine(obj.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path));
    }

    private sealed class ProbeEntry
    {
        public Task? ActiveTask;
        public DateTimeOffset TimedOutUntil;
    }

    private readonly TimeSpan _timeout;
    private readonly TimeSpan _timedOutCooldown;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, FileSystemInfo?> _resolveLink;
    private readonly ConcurrentDictionary<ProbeKey, ProbeEntry> _probes = new(ProbeKeyComparer.Instance);

    public BoundedPathProbe(TimeSpan? timeout = null)
        : this(timeout, timedOutCooldown: null, timeProvider: null, fileExists: null, directoryExists: null, resolveLink: null)
    {
    }

    internal BoundedPathProbe(
        TimeSpan? timeout,
        TimeSpan? timedOutCooldown,
        TimeProvider? timeProvider = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? directoryExists = null,
        Func<string, FileSystemInfo?>? resolveLink = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(2);
        _timedOutCooldown = timedOutCooldown ?? TimeSpan.FromSeconds(30);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _fileExists = fileExists ?? File.Exists;
        _directoryExists = directoryExists ?? Directory.Exists;
        _resolveLink = resolveLink ?? FileLinks.Resolve;
    }

    public bool FileExists(string path) =>
        RunBounded(ProbeKind.FileExists, path, () => _fileExists(path), fallback: false);

    public bool DirectoryExists(string path) =>
        RunBounded(ProbeKind.DirectoryExists, path, () => _directoryExists(path), fallback: false);

    public FileSystemInfo? ResolveLinkTarget(string path) =>
        RunBounded(ProbeKind.ResolveLinkTarget, path, () => _resolveLink(path), fallback: null);

    private T RunBounded<T>(ProbeKind kind, string path, Func<T> probe, T fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;

        TrimIfOversized();

        var key = new ProbeKey(kind, path);
        ProbeEntry entry;
        Task<T> task;

        while (true)
        {
            entry = _probes.GetOrAdd(key, static _ => new ProbeEntry());
            lock (entry)
            {
                if (!_probes.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
                    continue;

                var now = _timeProvider.GetUtcNow();
                if (entry.TimedOutUntil > now)
                    return fallback;

                if (entry.ActiveTask is Task<T> active && !active.IsCompleted)
                {
                    task = active;
                }
                else
                {
                    task = Task.Run(() => SafeInvoke(probe, fallback));
                    entry.ActiveTask = task;
                }

                break;
            }
        }

        if (task.Wait(_timeout))
        {
            lock (entry)
            {
                if (ReferenceEquals(entry.ActiveTask, task))
                    entry.ActiveTask = null;
                if (entry.ActiveTask is not { IsCompleted: false } && entry.TimedOutUntil <= _timeProvider.GetUtcNow())
                    _probes.TryRemove(new KeyValuePair<ProbeKey, ProbeEntry>(key, entry));
            }

            return task.Result;
        }

        lock (entry)
        {
            if (_probes.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                entry.TimedOutUntil = _timeProvider.GetUtcNow() + _timedOutCooldown;
        }

        return fallback;
    }

    private void TrimIfOversized()
    {
        if (_probes.Count <= MaxTrackedEntries)
            return;

        var now = _timeProvider.GetUtcNow();
        foreach (var pair in _probes)
        {
            lock (pair.Value)
            {
                if (pair.Value.ActiveTask is not { IsCompleted: false } && pair.Value.TimedOutUntil <= now)
                    _probes.TryRemove(pair);
            }
        }
    }

    private static T SafeInvoke<T>(Func<T> probe, T fallback)
    {
        try
        {
            return probe();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return fallback;
        }
    }
}
