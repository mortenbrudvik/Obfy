using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using Microsoft.Extensions.Logging;
using Obfy.App.Models;
using Obfy.App.Services;
using Obfy.Core.Models.Solution;
using Obfy.Core.Services.Solution;

namespace Obfy.App.Sessions;

/// <summary>
/// The list of files to protect, the output folder and the symbol-map option: lifted from the WPF
/// <c>FilesViewModel</c> without WPF or property-change plumbing. A singleton; the page reads an
/// <see cref="InputSnapshot"/> and calls methods by file id, and no rule lives in the page.
/// <para>
/// Every mutation runs under a lock, raises <see cref="Changed"/> and publishes <c>files.changed</c> after it, outside the
/// lock, once. The exceptions are <see cref="ApplyStartup"/>, <see cref="ApplyPreferences"/> and <see cref="InitializeAsync"/>:
/// they run before the shell may be ready, and the event publisher builds the web view on whichever thread first publishes,
/// so they change state and bump the revision but publish nothing. The page reads <c>files.get</c> when it loads.
/// </para>
/// <para>
/// Preferences are the last output folder, the symbol-map switch, and the symbol-map path. A <c>-o</c> folder from the command
/// line is for this run only and is never saved; typing a folder clears that flag.
/// </para>
/// </summary>
public sealed class InputSession : IDisposable
{
    private const string DefaultSymbolMapName = "symbolmap.json";

    private readonly object _gate = new();
    private readonly object _publishGate = new();
    private readonly object _preferenceGate = new();
    private readonly SemaphoreSlim _preferenceWriteGate = new(1, 1);
    private readonly DeferredPublishState _deferPublish = new();
    private readonly List<Entry> _entries = [];
    private readonly ISettingsService _settings;
    private readonly ISolutionAnalyzer? _analyzer;
    private readonly IShellLauncher? _shell;
    private readonly IEventPublisher? _events;
    private readonly ILogger<InputSession>? _logger;
    private readonly TimeSpan _preferenceDelay;
    private readonly TimeProvider _timeProvider;
    private readonly IPathProbe _probe;

    private string _outputFolder = string.Empty;
    private string? _outputWarning;
    private bool _writeSymbolMap;
    private string _symbolMapPath = string.Empty;
    private bool _sessionOutputOverride;
    private List<InputNotice> _notices = [];
    private long _revision;
    private long _lastPublishedRevision = -1;
    private int _preferenceVersion;
    private Task _preferenceSave = Task.CompletedTask;
    private CancellationTokenSource? _preferenceDebounce;
    private bool _disposed;

    /// <param name="settings">Where the preferences are kept.</param>
    /// <param name="analyzer">Expands a dropped solution or project; null refuses them with a notice.</param>
    /// <param name="shell">Opens folders for Reveal and OpenOutputFolder.</param>
    /// <param name="events">Where <c>files.changed</c> goes after every change; null for a session nobody listens to.</param>
    /// <param name="preferenceDelay">How long a preference change waits for the next one before it is saved. Default 300 ms; zero saves at once.</param>
    /// <param name="pathProbe">Asks whether a folder or file is there; the real file system, with a time limit, when null.</param>
    /// <param name="timeProvider">Clock and timer source for debouncing preference saves; <see cref="TimeProvider.System"/> when null.</param>
    public InputSession(
        ISettingsService settings,
        ISolutionAnalyzer? analyzer = null,
        IShellLauncher? shell = null,
        IEventPublisher? events = null,
        ILogger<InputSession>? logger = null,
        TimeSpan? preferenceDelay = null,
        IPathProbe? pathProbe = null,
        TimeProvider? timeProvider = null)
    {
        _settings = settings;
        _analyzer = analyzer;
        _shell = shell;
        _events = events;
        _logger = logger;
        _preferenceDelay = preferenceDelay ?? TimeSpan.FromMilliseconds(300);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _probe = pathProbe ?? new BoundedPathProbe();
        ReadPreferences();
    }

    /// <summary>Raised once after any change but a quiet one, on the thread that made it, outside the session's lock.</summary>
    public event Action? Changed;

    internal void BeginDeferPublish() => _deferPublish.Begin();

    internal bool EndDeferPublish() => _deferPublish.End();

    internal void PublishDeferred() => RaiseChanged();

    private void RaiseChanged()
    {
        if (_deferPublish.TryDefer())
            return;

        if (_events is { } events)
        {
            lock (_publishGate)
            {
                var snapshot = GetSnapshot();
                if (snapshot.Revision > _lastPublishedRevision)
                {
                    _lastPublishedRevision = snapshot.Revision;
                    events.Publish(AppEvents.FilesChanged, snapshot);
                }
            }
        }

        Changed?.Invoke();
    }

    // ---- Preferences -------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads the preferences from disk and applies them. Quiet: it runs at startup, before the page asks.
    /// </summary>
    public async Task InitializeAsync()
    {
        await _settings.LoadPreferencesAsync().ConfigureAwait(false);
        ApplyPreferences();
    }

    /// <summary>
    /// Copies the values the settings service holds onto the session. Call after the service has loaded them from disk
    /// (the constructor read what it held then). Quiet. Leaves a <c>-o</c> folder from the command line alone.
    /// </summary>
    public void ApplyPreferences() => ReadPreferences();

    /// <summary>
    /// Takes the preferences from the settings service. The saved folder is probed first and outside the lock: on a dead
    /// share the probe can stall, and a snapshot the page asks for meanwhile must not wait behind it. The values are written
    /// and the revision is bumped in one hold, as every other change does (<see cref="Revision"/>).
    /// </summary>
    private void ReadPreferences()
    {
        var writeSymbolMap = _settings.GenerateSymbolMap;
        var stored = _settings.LastOutputDirectory;
        var storedSymbolMapPath = TryNormalizeStoredSymbolMapPath(_settings.SymbolMapPath);

        bool overridden;
        lock (_gate)
            overridden = _sessionOutputOverride;

        // A folder from the command line is the folder: the saved one is not even looked at.
        var folderFound = !overridden && !string.IsNullOrWhiteSpace(stored) && _probe.DirectoryExists(stored);

        lock (_gate)
        {
            _revision++;
            _writeSymbolMap = writeSymbolMap;
            _symbolMapPath = storedSymbolMapPath;
            if (overridden || _sessionOutputOverride)
                return;

            if (!string.IsNullOrWhiteSpace(stored) && !folderFound)
            {
                _outputWarning = $"Saved output directory was not found: {stored}";
                _outputFolder = string.Empty;
                return;
            }

            _outputWarning = null;
            _outputFolder = stored ?? string.Empty;
        }
    }

    private static string TryNormalizeStoredSymbolMapPath(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return string.Empty;

        var value = stored.Trim();
        if (value.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || IsDevicePath(value) || !IsUsablePath(value))
            return string.Empty;

        return value;
    }

    /// <summary>
    /// Writes the current preferences through the settings service and waits for it, after any save already queued. A
    /// <c>-o</c> folder from the command line is not written.
    /// </summary>
    public async Task PersistPreferencesAsync()
    {
        // Cut a debounce short instead of waiting it out: the caller is usually shutting down.
        Task pending;
        lock (_preferenceGate)
        {
            _preferenceVersion++;
            if (_preferenceDebounce is { } debounce)
            {
                _preferenceDebounce = null;
                CancelAndDispose(debounce);
            }

            pending = _preferenceSave;
        }
        await pending.ConfigureAwait(false);
        await SavePreferencesSafeAsync(expectedVersion: null).ConfigureAwait(false);
    }

    private void QueuePreferenceSave()
    {
        lock (_preferenceGate)
        {
            if (_disposed)
                return;

            if (_preferenceDebounce is { } previous)
            {
                _preferenceDebounce = null;
                CancelAndDispose(previous);
            }

            var version = ++_preferenceVersion;
            if (_preferenceDelay <= TimeSpan.Zero)
            {
                _preferenceSave = SavePreferencesSafeAsync(version);
                return;
            }

            var debounce = _preferenceDebounce = new CancellationTokenSource();
            _preferenceSave = SavePreferencesDebouncedAsync(version, debounce.Token);
        }
    }

    private async Task SavePreferencesDebouncedAsync(int version, CancellationToken cancel)
    {
        try
        {
            await Task.Delay(_preferenceDelay, _timeProvider, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer change, or flushed by PersistPreferencesAsync, which writes the current state itself.
            return;
        }

        if (version != Volatile.Read(ref _preferenceVersion))
            return;

        await SavePreferencesSafeAsync(version).ConfigureAwait(false);
    }

    private async Task SavePreferencesSafeAsync(int? expectedVersion)
    {
        await _preferenceWriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (expectedVersion is { } expected && expected != Volatile.Read(ref _preferenceVersion))
                return;

            SettingsService.UiPreferences snapshot;
            lock (_gate)
            {
                var output = _sessionOutputOverride
                    ? _settings.LastOutputDirectory
                    : (_outputFolder.Length == 0 ? null : _outputFolder);
                var symbolMapPath = _symbolMapPath.Length == 0 ? null : _symbolMapPath;
                snapshot = new SettingsService.UiPreferences(output, _writeSymbolMap, symbolMapPath);
            }

            if (_settings is SettingsService concrete)
                await concrete.SavePreferencesAsync(snapshot).ConfigureAwait(false);
            else
                await _settings.SavePreferencesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning("Failed to save UI preferences ({ExceptionType})", ex.GetType().Name);
        }
        finally
        {
            _preferenceWriteGate.Release();
        }
    }

    public void Dispose()
    {
        lock (_preferenceGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_preferenceDebounce is { } pending)
            {
                _preferenceDebounce = null;
                CancelAndDispose(pending);
            }
        }
    }

    private static void CancelAndDispose(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
        finally
        {
            cts.Dispose();
        }
    }

    // ---- Adding and removing files -----------------------------------------------------------------------------

    /// <summary>
    /// Pre-analyzed files, notices, and configuration paths ready to commit into the session without disk I/O.
    /// </summary>
    public sealed class PreparedPaths
    {
        internal PreparedPaths(
            IReadOnlyList<Entry> incoming,
            IReadOnlyList<InputNotice> notices,
            IReadOnlyList<string> configs,
            int unsupportedCount,
            int missingCount,
            int notConfigurationCount)
        {
            Incoming = incoming;
            Notices = notices;
            Configs = configs;
            UnsupportedCount = unsupportedCount;
            MissingCount = missingCount;
            NotConfigurationCount = notConfigurationCount;
        }

        internal IReadOnlyList<Entry> Incoming { get; }
        internal IReadOnlyList<InputNotice> Notices { get; }
        internal IReadOnlyList<string> Configs { get; }
        internal int UnsupportedCount { get; }
        internal int MissingCount { get; }
        internal int NotConfigurationCount { get; }
    }

    /// <summary>
    /// Adds the supported files among <paramref name="paths"/>: assemblies and sources as themselves, solutions and
    /// projects as the rows they expand to. Unsupported, missing and duplicate paths are skipped; a path that cannot be
    /// read becomes a notice, never an exception. The first <c>.json</c> is handed back as the configuration to load.
    /// </summary>
    public AddPathsResult AddPaths(IEnumerable<string> paths) =>
        CommitPreparedPaths(PreparePaths(paths), publish: true);

    /// <summary>
    /// Inspects <paramref name="paths"/> on disk (existence, JSON configuration sniffing, file sizing, and solution/project
    /// expansion) without taking any session or coordinator lock.
    /// </summary>
    public PreparedPaths PreparePaths(IEnumerable<string> paths)
    {
        var incoming = new List<Entry>();
        var notices = new List<InputNotice>();
        var configs = new List<string>();
        var unsupported = new List<string>();
        var missing = new List<string>();
        var notConfigurations = new List<string>();

        foreach (var path in paths)
        {
            try
            {
                // A .json is a configuration, not an input (UI-058).
                switch (Classify(path))
                {
                    case PathKind.Configuration:
                        configs.Add(Path.GetFullPath(path));
                        continue;
                    case PathKind.NotConfiguration:
                        notConfigurations.Add(NameForNotice(path));
                        continue;
                    case PathKind.Unsupported:
                        unsupported.Add(NameForNotice(path));
                        continue;
                    case PathKind.Missing:
                        missing.Add(NameForNotice(path));
                        continue;
                }

                if (IsSolutionOrProjectExtension(Path.GetExtension(path)))
                    ExpandSolution(path, incoming, notices);
                else
                    incoming.Add(Entry.FromPath(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException
                or UnauthorizedAccessException or XmlException or InvalidOperationException)
            {
                // The path is the user's: it stays out of the log. The notice goes to the page, on this machine.
                _logger?.LogWarning("Skipped adding a file ({ExceptionType})", ex.GetType().Name);
                notices.Add(new InputNotice(NoticeLevel.Error, "Could not open file", $"{Path.GetFileName(path)}: {ex.Message}"));
            }
        }

        // Only the first configuration loads; say so for the rest.
        if (configs.Count > 1)
        {
            var ignored = string.Join(", ", configs.Skip(1).Select(Path.GetFileName));
            notices.Add(new InputNotice(
                NoticeLevel.Info,
                "Several configurations dropped",
                $"Only {Path.GetFileName(configs[0])} was used. Ignored: {ignored}."));
        }

        // What was skipped is said, one notice per reason however many files: the page is told, the log gets counts only.
        AddSkipNotice(notices, NoticeLevel.Warning, "Unsupported files skipped", unsupported,
            "not a file type Obfy can protect. Add .dll, .exe, .cs, .sln, .slnx, .csproj, .vbproj or .fsproj files.");
        AddSkipNotice(notices, NoticeLevel.Warning, "Files not found", missing, "not found, or not a file.");
        AddSkipNotice(notices, NoticeLevel.Warning, "Not an Obfy configuration", notConfigurations,
            "holds no Obfy settings, so it was not loaded.", ConfigFile.NotConfigurationNoticeCode);

        return new PreparedPaths(incoming, notices, configs, unsupported.Count, missing.Count, notConfigurations.Count);
    }

    /// <summary>
    /// Commits pre-analyzed paths into the session in memory (deduplicating against existing entries) and publishes
    /// <c>files.changed</c>. Safe to execute inside <see cref="RunCoordinator.WhileIdle"/>.
    /// </summary>
    public AddPathsResult CommitPreparedPaths(PreparedPaths prepared) =>
        CommitPreparedPaths(prepared, publish: true);

    internal AddPathsResult CommitPreparedPaths(PreparedPaths prepared, bool publish)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        var duplicates = new List<string>();
        var added = 0;
        bool changed;
        var notices = new List<InputNotice>(prepared.Notices);
        lock (_gate)
        {
            foreach (var entry in prepared.Incoming)
            {
                if (_entries.Exists(e => SamePath(e.Path, entry.Path)))
                {
                    duplicates.Add(entry.Name);
                    continue;
                }

                _entries.Add(entry.Clone());
                added++;
            }

            AddSkipNotice(notices, NoticeLevel.Info, "Already in the list", duplicates, "already in the list.");
            changed = added > 0 || notices.Count > 0;
            if (changed)
            {
                // Preserve existing notices when a drop adds no files and produces no notices (e.g. a config-only drop).
                _notices = notices;
                _revision++;
            }
        }

        var skipped = prepared.UnsupportedCount + prepared.MissingCount + prepared.NotConfigurationCount + duplicates.Count;
        if (skipped > 0)
        {
            _logger?.LogDebug(
                "Skipped {Unsupported} unsupported, {Missing} missing, {NotConfiguration} non-configuration and {Duplicate} duplicate path(s)",
                prepared.UnsupportedCount, prepared.MissingCount, prepared.NotConfigurationCount, duplicates.Count);
        }

        if (changed && publish)
            RaiseChanged();
        return new AddPathsResult(prepared.Configs.Count > 0 ? prepared.Configs[0] : null, added);
    }

    /// <summary>
    /// Applies process-start arguments: files and <c>-o</c> output folder. Quiet (see the class remarks). Returns what was
    /// found beyond the files, so the host can load a configuration among them.
    /// </summary>
    public AddPathsResult ApplyStartup(IReadOnlyList<string> args)
    {
        var parsed = StartupArguments.Parse(args);
        var prepared = PreparePaths(parsed.Files);
        PreparedOutputFolder? preparedOutput = null;
        string? outputError = null;

        if (!string.IsNullOrWhiteSpace(parsed.OutputDirectory))
        {
            try
            {
                preparedOutput = PrepareOutputFolder(parsed.OutputDirectory);
            }
            catch (ObfyApiException ex)
            {
                outputError = ex.Message;
            }
        }

        return CommitStartup(prepared, preparedOutput, outputError);
    }

    internal AddPathsResult CommitStartup(
        PreparedPaths prepared, PreparedOutputFolder? preparedOutput, string? outputError)
    {
        var result = CommitPreparedPaths(prepared, publish: false);

        if (preparedOutput is { } folder)
        {
            lock (_gate)
            {
                _outputFolder = folder.Value;
                _outputWarning = null;
                _sessionOutputOverride = true;
                _revision++;
            }
        }
        else if (outputError is not null)
        {
            AddNotice(new InputNotice(NoticeLevel.Error, "Invalid output folder", outputError), publish: false);
        }

        return result;
    }

    private static void AddSkipNotice(
        List<InputNotice> notices, NoticeLevel level, string title, List<string> names, string reason, string? code = null)
    {
        if (names.Count > 0)
            notices.Add(new InputNotice(level, title, $"{Summarize(names)}: {reason}", code));
    }

    /// <summary>The first few names, then how many more: a drop of fifty files is one short line.</summary>
    private static string Summarize(IReadOnlyList<string> names)
    {
        const int Shown = 3;
        var head = string.Join(", ", names.Take(Shown));
        return names.Count > Shown ? $"{head} and {names.Count - Shown} more" : head;
    }

    /// <summary>The last part of a path, for a message: a dropped folder has no file name, so its own name.</summary>
    private static string NameForNotice(string? path)
    {
        var text = path ?? string.Empty;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(text));
        return name.Length > 0 ? name : text.Length > 0 ? text : "(empty path)";
    }

    private void ExpandSolution(string path, List<Entry> incoming, List<InputNotice> notices)
    {
        if (_analyzer is null)
        {
            _logger?.LogError("Solution analyzer is not configured");
            notices.Add(new InputNotice(NoticeLevel.Error, "Could not open solution", "Solution analyzer is not configured."));
            return;
        }

        try
        {
            var plan = _analyzer.Analyze(path);
            var sessionSourcePath = string.IsNullOrWhiteSpace(plan.SourcePath) ? path : plan.SourcePath;
            foreach (var entry in plan.Entries)
                incoming.Add(Entry.FromSessionEntry(entry, sessionSourcePath));

            if (!plan.Entries.Any(static e => e.IsIncluded))
            {
                notices.Add(new InputNotice(
                    NoticeLevel.Warning, "Nothing to protect", "No built outputs found. Build Release and drop the solution again."));
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or ArgumentException
            or IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning("Failed to expand a solution ({ExceptionType})", ex.GetType().Name);
            notices.Add(new InputNotice(NoticeLevel.Error, "Could not open solution", $"{Path.GetFileName(path)}: {ex.Message}"));
        }
    }

    /// <summary>Removes a row. A row that is already gone is not an error: the page may be a step behind.</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            if (_entries.RemoveAll(e => e.Id == id) == 0)
                return;
            _notices = [];
            _revision++;
        }

        RaiseChanged();
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_entries.Count == 0 && _notices.Count == 0)
                return;
            _entries.Clear();
            _notices = [];
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>
    /// Includes or excludes a row. Excluding sets it Skipped; including sets it Pending and clears the reason and error.
    /// </summary>
    /// <exception cref="ObfyApiException">No row has that id.</exception>
    public void SetIncluded(string id, bool included)
    {
        lock (_gate)
        {
            var entry = Find(id);
            if (included == (entry.Status != FileStatus.Skipped))
                return;

            if (included)
            {
                entry.Status = FileStatus.Pending;
                entry.SkipReason = null;
                entry.Error = null;
            }
            else
            {
                // A row the analysis skipped keeps its own reason (UI-054); only a row that was never skipped is "Excluded".
                entry.Status = FileStatus.Skipped;
                entry.SkipReason = entry.OriginalSkipReason ?? "Excluded";
            }

            _notices = [];
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>Records what a run did to a row: its status, where it wrote, what failed, or why it skipped.</summary>
    /// <exception cref="ObfyApiException">No row has that id.</exception>
    public void SetFileResult(string id, FileStatus status, string? outputPath = null, string? error = null, string? skipReason = null)
    {
        lock (_gate)
        {
            var entry = Find(id);
            entry.Status = status;
            entry.Error = error;
            if (outputPath is not null)
                entry.OutputPath = outputPath;
            if (status == FileStatus.Skipped)
                entry.SkipReason = skipReason ?? entry.SkipReason ?? "Skipped";
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>Sets every row that is not skipped back to Pending and clears its error; skipped rows stay skipped.</summary>
    public void ResetStatus()
    {
        var changed = false;
        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                if (entry.Status == FileStatus.Skipped || (entry.Status == FileStatus.Pending && entry.Error is null))
                    continue;
                entry.Status = FileStatus.Pending;
                entry.Error = null;
                changed = true;
            }

            if (changed)
                _revision++;
        }

        if (changed)
            RaiseChanged();
    }

    // ---- Output folder and symbol map --------------------------------------------------------------------------

    internal readonly record struct PreparedOutputFolder(string Value);

    internal PreparedOutputFolder PrepareOutputFolder(string? folder) =>
        new(NormalizeFolder(folder));

    internal void CommitOutputFolder(PreparedOutputFolder folder)
    {
        lock (_gate)
        {
            if (folder.Value == _outputFolder && !_sessionOutputOverride && _outputWarning is null)
                return;

            _outputFolder = folder.Value;
            _outputWarning = null;
            _sessionOutputOverride = false;
            _settings.LastOutputDirectory = folder.Value.Length == 0 ? null : folder.Value;
            _notices = [];
            _revision++;
        }

        QueuePreferenceSave();
        RaiseChanged();
    }

    /// <summary>
    /// Sets the output folder from text the user typed or picked: trimmed and made absolute; empty clears it. The folder
    /// need not exist yet (a run creates it). The choice is saved as the next start's folder.
    /// </summary>
    /// <exception cref="ObfyApiException">The text is not a usable folder path, or names a file.</exception>
    public void SetOutputFolder(string? folder) =>
        CommitOutputFolder(PrepareOutputFolder(folder));

    public void SetWriteSymbolMap(bool enabled) => SetSymbolMap(enabled, null);

    /// <summary>
    /// Sets where the symbol map is written; empty goes back to the default (<c>symbolmap.json</c> in the output folder).
    /// A relative path resolves against the output folder. Only while the map is on.
    /// </summary>
    /// <exception cref="ObfyApiException">The map is off, or the text is not a path.</exception>
    public void SetSymbolMapPath(string? path) => SetSymbolMap(null, path ?? string.Empty);

    /// <summary>
    /// Atomically updates whether the symbol map is written and/or its path, validating both before changing either.
    /// </summary>
    /// <exception cref="ObfyApiException">The map is off when setting a path, or the text is not a path.</exception>
    public void SetSymbolMap(bool? enabled, string? path)
    {
        bool writeChanged;
        bool pathChanged;
        lock (_gate)
        {
            var nextEnabled = enabled ?? _writeSymbolMap;
            var nextPath = _symbolMapPath;
            pathChanged = false;
            if (path is not null)
            {
                nextPath = ValidateSymbolMapPath(path, nextEnabled);
                pathChanged = nextPath != _symbolMapPath;
            }

            writeChanged = nextEnabled != _writeSymbolMap;
            if (!writeChanged && !pathChanged)
                return;

            if (writeChanged)
            {
                _writeSymbolMap = nextEnabled;
                _settings.GenerateSymbolMap = nextEnabled;
            }

            if (pathChanged)
            {
                _symbolMapPath = nextPath;
                _settings.SymbolMapPath = nextPath.Length == 0 ? null : nextPath;
            }

            _notices = [];
            _revision++;
        }

        if (writeChanged || pathChanged)
            QueuePreferenceSave();
        RaiseChanged();
    }

    internal const string SymbolMapOffMessage = "Turn on the symbol map before choosing where it goes.";

    /// <summary>Throws <c>output.symbolMapOff</c> when the symbol map switch is off.</summary>
    public void EnsureSymbolMapEnabled()
    {
        lock (_gate)
        {
            if (!_writeSymbolMap)
                throw new ObfyApiException("output.symbolMapOff", SymbolMapOffMessage);
        }
    }

    private static string ValidateSymbolMapPath(string path, bool mapEnabled)
    {
        var value = path.Trim();
        if (!mapEnabled)
            throw new ObfyApiException("output.symbolMapOff", SymbolMapOffMessage);
        if (value.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ObfyApiException("output.invalidPath", "The symbol map path contains characters a path cannot hold.");
        // Empty is the default, not a path: Path.GetFullPath("") throws.
        if (value.Length > 0 && (IsDevicePath(value) || !IsUsablePath(value)))
            throw new ObfyApiException("output.invalidPath", "That is not a usable symbol map path.");
        return value;
    }

    private string NormalizeFolder(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;

        string full;
        try
        {
            if (trimmed.Contains('\0'))
                throw new ArgumentException("A path cannot hold a null character.");
            if (IsDevicePath(trimmed))
                throw new ArgumentException("A device path is not a folder Obfy can write to.");
            full = Path.GetFullPath(trimmed);
            if (IsDevicePath(full))
                throw new ArgumentException("A device path is not a folder Obfy can write to.");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            throw new ObfyApiException("output.invalidPath", $"That is not a usable folder path: {ex.Message}");
        }

        // Outside any lock, and bounded: a path on an unreachable share must not hold the caller.
        if (_probe.FileExists(full))
            throw new ObfyApiException("output.isFile", "That path is a file, not a folder.");

        var root = Path.GetPathRoot(full);
        return full == root ? full : Path.TrimEndingDirectorySeparator(full);
    }

    /// <summary>
    /// A Win32 device or extended-length path (<c>\\.\</c>, <c>\\?\</c>, the NT <c>\??\</c>), with either slash. Ordinary
    /// <c>\\server\share</c> paths are not. A run should not be pointed at either: <c>\\.\PhysicalDrive0</c> is a disk.
    /// </summary>
    private static bool IsDevicePath(string text)
    {
        var normal = text.Replace('/', '\\');
        return normal.StartsWith(@"\\.\", StringComparison.Ordinal)
            || normal.StartsWith(@"\\?\", StringComparison.Ordinal)
            || normal.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    // ---- What a run needs --------------------------------------------------------------------------------------

    /// <summary>
    /// Counts every change to the rows, the output folder, the symbol-map choice and the notices; it is how
    /// <see cref="RunCoordinator"/> confirms that what <see cref="CaptureRun"/> read is still what the session holds.
    /// Read without the lock, on purpose: the caller holds a lock of its own that <c>IsRunning</c>, <c>EnsureNotRunning</c>
    /// and <c>WhileIdle</c> wait on, so avoiding this session's lock keeps the check lock-free and avoids contention with
    /// concurrent reads. Writes are under the lock, together with the change they count, so a read sees a revision no later
    /// than the change it belongs to: at worst a change that is landing now is counted as landing after.
    /// </summary>
    public long Revision => Volatile.Read(ref _revision);

    /// <summary>
    /// Where a run writes, by the one rule the hint on the page also uses. With <paramref name="merge"/> and two or more
    /// included assemblies the result is merged; two or more included assemblies, or any from a solution, are a closed set;
    /// otherwise each file goes next to its input. Nothing is created.
    /// </summary>
    public OutputPlan PlanOutput(bool merge)
    {
        List<Entry> inputs;
        string? folder;
        lock (_gate)
        {
            inputs = IncludedLocked();
            folder = _outputFolder.Length == 0 ? null : _outputFolder;
        }

        return BuildPlan(inputs, merge, folder);
    }

    /// <summary>
    /// What a run reads from the list, in one read under one lock: the included rows, the skipped ones, the plan made from
    /// exactly those rows, the symbol-map location and the <see cref="Revision"/> they were read at. Use this, not
    /// <see cref="IncludedInputs"/> and <see cref="PlanOutput"/> one after the other, which a concurrent edit could split.
    /// <para>
    /// Output planning (which checks <c>Directory.Exists</c> for multi-file C# layouts) and collision detection run after the
    /// lock is released so the session stays answerable on slow shares. The caller that acts on <see cref="RunInput.Collision"/>
    /// compares <see cref="RunInput.Revision"/> with <see cref="Revision"/> first.
    /// </para>
    /// </summary>
    public RunInput CaptureRun(bool merge)
    {
        List<Entry> inputs;
        string? folder;
        List<InputFile> included;
        List<FileRow> skipped;
        string? symbolMapPath;
        long revision;
        lock (_gate)
        {
            inputs = IncludedLocked();
            folder = _outputFolder.Length == 0 ? null : _outputFolder;
            included = inputs
                .Select(e => new InputFile(e.Id, e.Path, e.Kind, e.Origin == FileOrigin.Solution, e.Hints))
                .ToList();
            skipped = _entries.Where(e => e.Status == FileStatus.Skipped).Select(ToRow).ToList();
            symbolMapPath = _writeSymbolMap ? ResolveSymbolMapLocked() : null;
            revision = _revision;
        }

        // Outside the lock: planning multi-file C# outputs checks Directory.Exists, and collision detection asks about links.
        var plan = BuildPlan(inputs, merge, folder);
        var defaultPlan = folder is not null ? BuildPlan(inputs, merge, folder: null) : null;
        var listed = included.Select(static f => f.Path).Concat(skipped.Select(static r => r.Path));
        return new RunInput(
            included,
            skipped,
            plan,
            folder is not null,
            symbolMapPath,
            OutputCollisions.Find(listed, plan, defaultPlan, symbolMapPath, _probe),
            revision);
    }

    /// <summary>The symbol map's file: the typed path (a relative one against the output folder), or the default name there.</summary>
    public string ResolveSymbolMapPath()
    {
        lock (_gate)
            return ResolveSymbolMapLocked();
    }

    /// <summary>The included rows a run protects: assemblies and sources, not projects without output.</summary>
    public IReadOnlyList<InputFile> IncludedInputs()
    {
        lock (_gate)
            return IncludedLocked()
                .Select(e => new InputFile(e.Id, e.Path, e.Kind, e.Origin == FileOrigin.Solution, e.Hints))
                .ToList();
    }

    /// <summary>
    /// The rows a run protects: included assemblies and sources, in list order. The one source of "which files" for the
    /// output name, the symbol-map location, the mode hint and the run (UI-053), so excluding a row changes all of them.
    /// </summary>
    private List<Entry> IncludedLocked() =>
        _entries.Where(e => e.Status != FileStatus.Skipped && e.Kind != FileKind.Project).ToList();

    /// <summary>
    /// The plan for the included rows with <paramref name="folder"/> as the output folder (null: the defaults). The one
    /// place that decides where each file is written: the hint, the run (<see cref="OutputPlan.OutputPathFor"/>) and the
    /// check that no output replaces a listed file (<see cref="OutputCollisions"/>) all read it. When
    /// <paramref name="includeOutputs"/> is false, only the mode and hint are computed (no file-system checks).
    /// </summary>
    private static OutputPlan BuildPlan(List<Entry> inputs, bool merge, string? folder, bool includeOutputs = true)
    {
        if (inputs.Count == 0)
            return new OutputPlan(OutputMode.None, null, null, string.Empty, []);

        var assemblies = inputs.Where(e => e.Kind == FileKind.Assembly).ToList();

        if (merge && inputs.Count >= 2 && assemblies.Count == inputs.Count)
        {
            var primary = assemblies[0];
            var directory = folder ?? DirectoryOf(primary);
            var path = Path.Combine(directory, MergedName(primary.Path));
            List<PlannedOutput> outputs = includeOutputs ? [new PlannedOutput(primary.Path, path)] : [];
            return new OutputPlan(
                OutputMode.Merge, directory, path, $"Merges {inputs.Count} assemblies into {path}.", outputs);
        }

        if (assemblies.Count >= 2 || inputs.Any(e => e.Origin == FileOrigin.Solution))
        {
            var directory = folder ?? DefaultClosedSetFolder(inputs, assemblies);
            var outputs = includeOutputs ? ClosedSetOutputs(inputs, assemblies, directory) : [];
            return new OutputPlan(
                OutputMode.ClosedSet, directory, null, $"Writes the protected assemblies to {directory}.", outputs);
        }

        var eachOutputs = includeOutputs ? EachOutputs(inputs, folder) : [];
        return new OutputPlan(OutputMode.Each, folder, null, EachHint(inputs, folder), eachOutputs);
    }

    /// <summary>
    /// What a run of separate files writes, as <c>RunCoordinator.EachAsync</c> does it: with no folder a file goes next to
    /// its input as <c>name.obfuscated.ext</c> and two or more C# files are compiled together into <c>obfy-src</c> next to
    /// the first of them; with a folder every file goes there under its own name.
    /// </summary>
    private static string EachHint(List<Entry> inputs, string? folder)
    {
        if (inputs.Count == 1)
        {
            return folder is null
                ? $"Writes {ObfuscatedName(inputs[0])} next to the input."
                : $"Writes {inputs[0].Name} to {folder}.";
        }

        if (folder is not null)
            return $"Writes each file to {folder}.";

        var sources = inputs.Where(e => e.Kind == FileKind.Source).ToList();
        if (sources.Count < 2)
            return "Writes each file next to its input as name.obfuscated.ext.";

        var sourceFolder = DefaultSourceFolder(sources[0]);
        return sources.Count == inputs.Count
            ? $"Compiles the C# files together and writes them to {sourceFolder}."
            : $"Compiles the C# files together and writes them to {sourceFolder}; the other file goes next to its input as name.obfuscated.ext.";
    }

    /// <summary>
    /// The files <c>RunCoordinator.EachAsync</c> writes: two or more C# files are one compilation, laid out by the engine
    /// under the chosen folder or <c>obfy-src</c> beside the first; every other file is written alone, under its own name in
    /// the chosen folder or as <c>name.obfuscated.ext</c> beside its input.
    /// </summary>
    private static List<PlannedOutput> EachOutputs(List<Entry> inputs, string? folder)
    {
        var outputs = new List<PlannedOutput>(inputs.Count);
        var sources = inputs.Where(e => e.Kind == FileKind.Source).ToList();
        var separate = inputs;

        if (sources.Count >= 2)
        {
            var sourceFolder = folder ?? DefaultSourceFolder(sources[0]);
            var written = Obfy.Core.Services.SourceProcessor.PlanMultiFileOutputPaths([.. sources.Select(static s => s.Path)], sourceFolder);
            for (var i = 0; i < sources.Count; i++)
                outputs.Add(new PlannedOutput(sources[i].Path, written[i]));
            separate = inputs.Where(e => e.Kind != FileKind.Source).ToList();
        }

        foreach (var entry in separate)
        {
            var path = folder is null
                ? Path.Combine(DirectoryOf(entry), ObfuscatedName(entry))
                : Path.Combine(folder, entry.Name);
            outputs.Add(new PlannedOutput(entry.Path, path));
        }

        return outputs;
    }

    /// <summary>
    /// The files a closed set writes under <paramref name="directory"/>: the engine's own names for the assemblies (a shared
    /// name goes into a folder of its own), nothing for the C# files, which a closed set skips. With no assembly at all the
    /// run falls back to separate files in that folder, and so does this.
    /// </summary>
    private static List<PlannedOutput> ClosedSetOutputs(List<Entry> inputs, List<Entry> assemblies, string directory)
    {
        if (assemblies.Count == 0)
            return EachOutputs(inputs, directory);

        var relative = ClosedSetProcessor.PlanRelativeOutputPaths([.. assemblies.Select(static a => a.Path)]);
        return [.. assemblies.Select((a, i) => new PlannedOutput(a.Path, Path.Combine(directory, relative[i])))];
    }

    private static string DefaultClosedSetFolder(List<Entry> inputs, List<Entry> assemblies)
    {
        var sessionSource = inputs.FirstOrDefault(static e => !string.IsNullOrEmpty(e.SessionSourcePath))?.SessionSourcePath;
        var anchorDirectory = sessionSource is not null
            ? DirectoryOf(sessionSource)
            : DirectoryOf(assemblies.FirstOrDefault() ?? inputs[0]);
        return Path.Combine(anchorDirectory, "obfy-out");
    }

    private static string DefaultSourceFolder(Entry first) => Path.Combine(DirectoryOf(first), "obfy-src");

    /// <summary>
    /// Runs on every snapshot, so it must never throw on what the user typed: a typed path that cannot be made absolute
    /// against the output folder (set-time checks cannot know the folder it will be combined with) falls back to the
    /// default name in that folder.
    /// </summary>
    private string ResolveSymbolMapLocked()
    {
        var baseDirectory = _outputFolder.Length > 0
            ? _outputFolder
            : IncludedLocked() is [var first, ..] ? DirectoryOf(first) : ".";
        var name = _symbolMapPath.Length > 0 ? _symbolMapPath : DefaultSymbolMapName;
        try
        {
            return Path.GetFullPath(Path.Combine(baseDirectory, name));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            try
            {
                return Path.GetFullPath(Path.Combine(baseDirectory, DefaultSymbolMapName));
            }
            catch (Exception inner) when (inner is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                return DefaultSymbolMapName;
            }
        }
    }

    private static bool IsUsablePath(string value)
    {
        try
        {
            Path.GetFullPath(value);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    private static string DirectoryOf(Entry entry) => DirectoryOf(entry.Path);

    private static string DirectoryOf(string path) => Path.GetDirectoryName(path) ?? ".";

    private static string ObfuscatedName(Entry entry) => SuffixedName(entry.Name, "obfuscated");

    private static string MergedName(string path) => SuffixedName(path, "merged");

    private static string SuffixedName(string path, string suffix) =>
        $"{Path.GetFileNameWithoutExtension(path)}.{suffix}{Path.GetExtension(path)}";

    // ---- Reveal and open ---------------------------------------------------------------------------------------

    /// <summary>Shows a row's output in the file browser, selected. A row without output, or whose output is gone, is a notice.</summary>
    /// <exception cref="ObfyApiException">No row has that id.</exception>
    public void Reveal(string id)
    {
        string name;
        string? path;
        lock (_gate)
        {
            var entry = Find(id);
            name = entry.Name;
            path = entry.OutputPath;
            _notices = [];
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            AddNotice(new InputNotice(NoticeLevel.Warning, "No output yet", $"{name} has no output path.", "output.open"), publish: true);
            return;
        }

        if (_probe.FileExists(path))
        {
            Launch(shell => shell.RevealFile(path));
            return;
        }

        if (_probe.DirectoryExists(path))
        {
            Launch(shell => shell.OpenFolder(path));
            return;
        }

        AddNotice(new InputNotice(NoticeLevel.Warning, "Output not found", path, "output.open"), publish: true);
    }

    /// <summary>
    /// Opens the folder the output went to: that of the last row with output that is still there, else the chosen output
    /// folder. Neither is a notice.
    /// </summary>
    public void OpenOutputFolder()
    {
        string[] outputs;
        string chosen;
        lock (_gate)
        {
            outputs = _entries.Select(e => e.OutputPath).Where(p => !string.IsNullOrEmpty(p)).Reverse().ToArray()!;
            chosen = _outputFolder;
            _notices = [];
        }

        // Asked outside the lock: a path on a dead share can stall the probe.
        string? directory = null;
        foreach (var path in outputs)
        {
            if (_probe.FileExists(path))
                directory = Path.GetDirectoryName(path);
            else if (_probe.DirectoryExists(path))
                directory = path;
            if (directory is not null)
                break;
        }

        if (directory is null && chosen.Length > 0 && _probe.DirectoryExists(chosen))
            directory = chosen;

        if (string.IsNullOrEmpty(directory))
        {
            AddNotice(
                new InputNotice(NoticeLevel.Warning, "Output folder not found", "There is no output folder to open yet.", "output.open"),
                publish: true);
            return;
        }

        Launch(shell => shell.OpenFolder(directory));
    }

    private void Launch(Action<IShellLauncher> open)
    {
        try
        {
            if (_shell is null)
                throw new IOException("No file browser is available.");
            open(_shell);
        }
        catch (IOException ex)
        {
            AddNotice(new InputNotice(NoticeLevel.Error, "Could not open output", ex.Message, "output.open"), publish: true);
            return;
        }

        // The notices the action cleared are gone; tell the page.
        lock (_gate)
            _revision++;
        RaiseChanged();
    }

    /// <summary>Adds a message to what the page shows for the last change.</summary>
    public void Notify(NoticeLevel level, string title, string message) =>
        AddNotice(new InputNotice(level, title, message), publish: true);

    /// <summary>Adds a notice to what the page shows for the last change.</summary>
    public void AddNotice(NoticeLevel level, string title, string message, bool publish = true) =>
        AddNotice(new InputNotice(level, title, message), publish);

    public void AddNotice(InputNotice notice, bool publish = true)
    {
        lock (_gate)
        {
            _notices = [.. _notices, notice];
            _revision++;
        }

        if (publish)
            RaiseChanged();
    }

    /// <summary>
    /// Replaces any notice matching <paramref name="code"/> or whose title or message starts with <paramref name="prefix"/>,
    /// or clears matching notices when <paramref name="message"/> is <c>null</c> or empty. Unrelated notices are preserved.
    /// </summary>
    public void ReplaceNoticeWithPrefix(
        string prefix,
        NoticeLevel level,
        string title,
        string? message,
        bool publish = true,
        string? code = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);

        bool changed;
        lock (_gate)
        {
            var filtered = _notices
                .Where(n => !((!string.IsNullOrEmpty(code) && string.Equals(n.Code, code, StringComparison.Ordinal))
                    || n.Message.StartsWith(prefix, StringComparison.Ordinal)
                    || n.Title.StartsWith(prefix, StringComparison.Ordinal)))
                .ToList();
            var hadMatch = filtered.Count != _notices.Count;
            if (!string.IsNullOrEmpty(message))
                filtered.Add(new InputNotice(level, title, message, code));

            changed = hadMatch || !string.IsNullOrEmpty(message);
            if (!changed)
                return;

            _notices = filtered;
            _revision++;
        }

        if (publish)
            RaiseChanged();
    }

    // ---- Snapshot ----------------------------------------------------------------------------------------------

    public InputSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var inputs = IncludedLocked();
            var folder = _outputFolder.Length == 0 ? null : _outputFolder;
            var plan = BuildPlan(inputs, merge: false, folder, includeOutputs: false);
            var mergePlan = BuildPlan(inputs, merge: true, folder, includeOutputs: false);
            return new InputSnapshot(
                _revision,
                _entries.Select(ToRow).ToList(),
                inputs.Count > 0,
                _outputFolder,
                plan.Hint,
                mergePlan.Hint,
                _outputWarning,
                _writeSymbolMap,
                _symbolMapPath,
                _writeSymbolMap ? ResolveSymbolMapLocked() : null,
                _notices.ToList());
        }
    }

    private static FileRow ToRow(Entry e) => new(
        e.Id, e.Name, e.Path, e.Origin, e.Kind, e.Size, FormatSize(e.Size),
        e.Status != FileStatus.Skipped, e.Status, e.SkipReason, e.OutputPath, e.Error);

    private static string FormatSize(long size) => size switch
    {
        < 1024 => $"{size} B",
        < 1024 * 1024 => $"{size / 1024.0:0.#} KB",
        _ => $"{size / (1024.0 * 1024.0):0.#} MB"
    };

    private Entry Find(string id) =>
        _entries.Find(e => e.Id == id) ?? throw new ObfyApiException("files.notFound", "That file is not in the list.");

    // ---- Paths -------------------------------------------------------------------------------------------------

    /// <summary>Whether any dropped path is something the list or the settings would take.</summary>
    public static bool CanAcceptDrop(IEnumerable<string>? paths) =>
        paths != null && paths.Any(path => IsSupportedInputPath(path) || IsConfigPath(path));

    /// <summary>
    /// An existing <c>.json</c> file to load as the configuration: a JSON object with at least one Obfy setting in it
    /// (<c>level</c>, <c>stringEncryption</c>, ...; any letter case). A <c>MyApp.deps.json</c> or <c>runtimeconfig.json</c>
    /// is not, and loading one would make it the file Save writes over. A file that cannot be read or parsed does count,
    /// so the loader names the problem; it adopts nothing from it.
    /// </summary>
    public static bool IsConfigPath(string path) => Classify(path) == PathKind.Configuration;

    /// <summary>An existing assembly, C# source, solution or project file.</summary>
    public static bool IsSupportedInputPath(string path) => Classify(path) == PathKind.Supported;

    /// <summary>What a path is to the list. Never throws on what the user dropped.</summary>
    private enum PathKind
    {
        /// <summary>Not a file that exists (also a folder).</summary>
        Missing,

        /// <summary>A file of a kind Obfy does not take.</summary>
        Unsupported,

        /// <summary>An assembly, C# source, solution or project.</summary>
        Supported,

        /// <summary>A <c>.json</c> to load as the configuration.</summary>
        Configuration,

        /// <summary>A <c>.json</c> that holds no Obfy settings.</summary>
        NotConfiguration
    }

    private static PathKind Classify(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return PathKind.Missing;

            var ext = Path.GetExtension(path);
            if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                return HoldsObfySettings(path) ? PathKind.Configuration : PathKind.NotConfiguration;

            var supported = ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                || IsSolutionOrProjectExtension(ext);
            return supported ? PathKind.Supported : PathKind.Unsupported;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return PathKind.Missing;
        }
    }

    /// <summary>A configuration is a few kilobytes; nothing near this size is one, and it is not worth reading.</summary>
    private const long MaxConfigurationBytes = 16 * 1024 * 1024;

    /// <summary>The top-level names <see cref="Obfy.Core.Models.ObfySettings"/> reads, from the model itself so a new setting needs no second list.</summary>
    private static readonly HashSet<string> SettingsKeys = BuildSettingsKeys();

    private static HashSet<string> BuildSettingsKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in typeof(Obfy.Core.Models.ObfySettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetSetMethod() is null
                || property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
                continue;
            keys.Add(property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name);
        }

        return keys;
    }

    private static bool HoldsObfySettings(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxConfigurationBytes)
                return false;

            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.EnumerateObject().Any(p => SettingsKeys.Contains(p.Name));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Not told apart from a configuration here: the loader fails on it, says why, and adopts nothing.
            return true;
        }
    }

    private static bool IsSolutionOrProjectExtension(string ext) =>
        ext.Equals(".sln", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase);

    private static bool SamePath(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>One row's state. Private: callers see <see cref="FileRow"/> and <see cref="InputFile"/>.</summary>
    internal sealed class Entry
    {
        public Entry Clone() => (Entry)MemberwiseClone();
        public required string Id { get; init; }
        public required string Path { get; init; }
        public required string Name { get; init; }
        public long Size { get; init; }
        public FileOrigin Origin { get; init; }
        public FileKind Kind { get; init; }
        public FileStatus Status { get; set; } = FileStatus.Pending;
        public string? SkipReason { get; set; }

        /// <summary>The reason the analysis gave when it skipped the row; kept when the row is included and excluded again.</summary>
        public string? OriginalSkipReason { get; init; }

        public string? OutputPath { get; set; }
        public string? Error { get; set; }
        public ProjectSettingsHints? Hints { get; init; }
        public string? SessionSourcePath { get; init; }

        public static Entry FromPath(string path) => Create(path, FileOrigin.Added, FileStatus.Pending, null, null);

        public static Entry FromSessionEntry(ProjectProtectionEntry entry, string? sessionSourcePath = null) => Create(
            entry.OutputPath ?? entry.ProjectPath,
            FileOrigin.Solution,
            entry.IsIncluded ? FileStatus.Pending : FileStatus.Skipped,
            entry.IsIncluded ? null : entry.SkipMessage ?? entry.SkipReason.ToString(),
            entry.Hints,
            sessionSourcePath);

        private static Entry Create(
            string path,
            FileOrigin origin,
            FileStatus status,
            string? skipReason,
            ProjectSettingsHints? hints,
            string? sessionSourcePath = null)
        {
            var full = System.IO.Path.GetFullPath(path);
            var fullSessionSource = string.IsNullOrWhiteSpace(sessionSourcePath)
                ? null
                : System.IO.Path.GetFullPath(sessionSourcePath);
            var info = new FileInfo(full);
            var ext = info.Extension;
            return new Entry
            {
                Id = IdOf(full),
                Path = full,
                Name = info.Name,
                Size = info.Exists ? info.Length : 0,
                Origin = origin,
                Kind = ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    ? FileKind.Assembly
                    : ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) ? FileKind.Source : FileKind.Project,
                Status = status,
                SkipReason = skipReason,
                OriginalSkipReason = skipReason,
                Hints = hints,
                SessionSourcePath = fullSessionSource
            };
        }

        /// <summary>Twelve hex digits of the path's hash: the same path always has the same id.</summary>
        private static string IdOf(string fullPath) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())), 0, 6).ToLowerInvariant();
    }
}
