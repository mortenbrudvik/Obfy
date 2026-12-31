using Obfy.App.Models;
using Obfy.App.Services;
using Obfy.Core.Models;
using Obfy.Core.Utilities;

namespace Obfy.App.Sessions;

/// <summary>
/// The protection settings, level presets and everything the page needs to draw them: lifted from the WPF
/// <c>SettingsViewModel</c> without WPF or property-change plumbing. A singleton; the page reads a
/// <see cref="SettingsSnapshot"/> and sends patches, and no rule lives in the page.
/// <para>
/// State is one <see cref="ObfySettings"/> working copy. A loaded configuration is cloned into it whole, so fields no
/// option edits survive load, run and save. Every mutation runs under a lock and raises <see cref="Changed"/> after it,
/// outside the lock, once.
/// </para>
/// <para>
/// The level is Custom exactly when a preset-governed option was edited by hand. Options that are independent of the
/// level (runtime profile, watermark, signing, packing, merge, embedding, incremental cache, the inclusion and
/// exclusion lists) neither flip it nor are touched by a Custom restore.
/// </para>
/// </summary>
public sealed class ProtectionSession
{
    private static readonly IReadOnlyList<TechniqueDef> Techniques =
    [
        new("dependencyEmbedding", GatedByProfile: true),
        new("stringEncryption"),
        new("constantEncryption"),
        new("resourceEncryption"),
        new("antiDebug"),
        new("antiDump", GatedByProfile: true),
        // antiDecompiler hosts antiDecompiler.antiMetadataAnalysis in SettingFields (mapped to
        // Protection.AntiMetadataAnalysis); antiDecompiler itself stays available on all profiles
        // while RuntimeProfileGating disables AntiMetadataAnalysis (and UnmanagedStrings) off Default.
        new("antiDecompiler"),
        new("watermark"),
        new("antiTamper", GatedByProfile: true),
        // virtualization hosts virtualization.nativeOffload in SettingFields (mapped to
        // Protection.NativeOffload); virtualization itself stays available on all profiles
        // while RuntimeProfileGating disables NativeOffload off Default.
        new("virtualization", GatedByProfile: false),
        new("methodEncryption", GatedByProfile: true),
        new("controlFlow"),
        new("referenceProxy"),
        new("symbolRenaming"),
        new("metadataRemoval"),
        new("assemblyMerge"),
        new("signing"),
        new("packing", GatedByProfile: true),
        new("incremental"),
        new("reproducible"),
    ];

    private readonly object _gate = new();
    private readonly object _publishGate = new();
    private readonly DeferredPublishState _deferPublish = new();
    private ObfySettings _settings = new();
    private ObfySettings? _customSnapshot;
    private ObfuscationLevel _basePreset = ObfuscationLevel.Standard;
    private string? _configPath;
    private bool _dirty;
    private PendingConfigDropState? _pendingConfigDrop;
    private long _revision;
    private long _lastPublishedRevision = -1;
    private readonly IEventPublisher? _events;
    private readonly Func<string, bool> _fileExists;

    /// <param name="events">Where <c>settings.changed</c> goes after every change; null for a session nobody listens to.</param>
    /// <param name="fileExists">Whether the signing key file exists; null uses a bounded <see cref="IPathProbe"/>. A seam for tests.</param>
    /// <param name="pathProbe">Bounded file-system probe used when <paramref name="fileExists"/> is null.</param>
    public ProtectionSession(IEventPublisher? events = null, Func<string, bool>? fileExists = null, IPathProbe? pathProbe = null)
    {
        _events = events;
        _fileExists = fileExists ?? (pathProbe ?? new BoundedPathProbe()).FileExists;
    }

    /// <summary>Raised once after any change, on the thread that made it, outside the session's lock.</summary>
    public event Action? Changed;

    internal void BeginDeferPublish() => _deferPublish.Begin();

    internal bool EndDeferPublish() => _deferPublish.End();

    internal void PublishDeferred() => RaiseChanged();

    /// <summary>
    /// After a change: builds the snapshot outside the publish lock (so key-file probes do not stall other publishers),
    /// pushes <c>settings.changed</c> in monotonic revision order, then raises <see cref="Changed"/>. Always outside the lock.
    /// </summary>
    private void RaiseChanged()
    {
        if (_deferPublish.TryDefer())
            return;

        if (_events is { } events)
        {
            var snapshot = GetSnapshot();
            lock (_publishGate)
            {
                if (snapshot.Revision > _lastPublishedRevision)
                {
                    _lastPublishedRevision = snapshot.Revision;
                    events.Publish(AppEvents.SettingsChanged, snapshot);
                }
            }
        }

        Changed?.Invoke();
    }

    public ObfuscationLevel Level
    {
        get
        {
            lock (_gate)
                return _settings.Level;
        }
    }

    /// <summary>Applies one option; see <see cref="Update"/>.</summary>
    public void UpdateSetting(string key, object? value) =>
        Update(new Dictionary<string, object?> { [key] = value });

    /// <summary>
    /// Applies a patch of <c>id.name</c> keys (for example <c>controlFlow.enabled</c>, <c>runtimeProfile</c>,
    /// <c>exclusions.types</c>) to values: bool, whole number, text (enum names, case-insensitive) or a list of text.
    /// All-or-nothing: an unknown key or a bad value throws before anything changes.
    /// </summary>
    /// <exception cref="ObfyApiException">An unknown key or a value of the wrong type.</exception>
    public void Update(IReadOnlyDictionary<string, object?> patch)
    {
        var changed = false;
        lock (_gate)
        {
            foreach (var (key, _) in patch)
            {
                if (!SettingFields.ByKey.ContainsKey(key))
                    throw new ObfyApiException("settings.unknownField", $"Unknown setting: {key}");
            }

            // Work on a copy so a bad value half-way through leaves the session as it was.
            var working = _settings.Clone();
            foreach (var (key, value) in patch)
                SettingFields.ByKey[key].Write(working, value);

            // The proxy rule: proxying external calls needs the proxy on, and turning the proxy off clears it.
            // A patch that touches the proxy switch decides; otherwise the external-calls switch pulls it on.
            if (patch.ContainsKey("referenceProxy.enabled") && !working.Protection.ReferenceProxy)
                working.Protection.ProxyExternalCalls = false;
            else if (working.Protection.ProxyExternalCalls)
                working.Protection.ReferenceProxy = true;

            // The lazy/JIT-hook method-encryption rule: both modes need method encryption on, and turning it off clears both.
            // A patch that touches methodEncryption.enabled decides; otherwise either mode pulls method encryption on.
            if (patch.ContainsKey("methodEncryption.enabled") && !working.Protection.MethodEncryption)
            {
                working.Protection.LazyMethodEncryption = false;
                working.Protection.JitHookMethodEncryption = false;
            }
            else if (working.Protection.LazyMethodEncryption || working.Protection.JitHookMethodEncryption)
            {
                working.Protection.MethodEncryption = true;
            }

            // The stealth/mobile-RASP anti-debug rule: both need anti-debug on, and turning anti-debug off clears both.
            if (patch.ContainsKey("antiDebug.enabled") && !working.Protection.AntiDebug)
            {
                working.Protection.AntiDebugStealth = false;
                working.Protection.Rasp.EnableMobileRasp = false;
            }
            else if (working.Protection.AntiDebugStealth || working.Protection.Rasp.EnableMobileRasp)
            {
                working.Protection.AntiDebug = true;
            }

            // Native C11 VM requires virtualization to be enabled.
            if (patch.ContainsKey("virtualization.enabled") && !working.Virtualization.Enabled)
                working.Virtualization.NativeVm = false;
            else if (working.Virtualization.NativeVm)
                working.Virtualization.Enabled = true;

            // The self-contained / polymorphic packing rule: singleFileBundle requires selfContained; all require packing.
            if (patch.ContainsKey("packing.enabled") && !working.Packing.Enabled)
            {
                working.Packing.SelfContained = false;
                working.Packing.SingleFileBundle = false;
                working.Packing.PolymorphicKeySchedule = false;
            }
            else if (patch.ContainsKey("packing.selfContained") && !working.Packing.SelfContained)
            {
                working.Packing.SingleFileBundle = false;
            }
            else if (working.Packing.SingleFileBundle)
            {
                working.Packing.SelfContained = true;
                working.Packing.Enabled = true;
            }
            else if (working.Packing.SelfContained || working.Packing.PolymorphicKeySchedule)
            {
                working.Packing.Enabled = true;
            }

            // Setting a non-whitespace seed activates reproducible mode unless explicitly disabled in the same patch.
            if (patch.ContainsKey("reproducible.seed")
                && !string.IsNullOrWhiteSpace(working.Seed)
                && !patch.ContainsKey("reproducible.enabled"))
            {
                working.Reproducible = true;
            }

            // antiDecompiler.antiMetadataAnalysis maps to Protection.AntiMetadataAnalysis, which runs
            // independently of Protection.AntiDecompiler.Enabled as a Default-profile PE post-processor,
            // so it is intentionally not coupled to antiDecompiler.enabled.

            // virtualization.nativeOffload maps to Protection.NativeOffload, which runs independently
            // of Virtualization.Enabled on Default x64 runtimes, so it is not coupled to virtualization.enabled.

            // Judge by the result, so a patch that nets out to nothing changes nothing.
            var differing = SettingFields.All.Where(f => !f.SameValue(_settings, working)).ToList();
            changed = differing.Count > 0;
            var governedChanged = differing.Any(f => !f.LevelIndependent);
            if (!changed)
                return;

            _settings = working;
            if (governedChanged)
                MarkCustom();
            _dirty = true;
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>
    /// Selects a level. A preset replaces the preset-governed options (and resets packing, incremental cache and
    /// virtualization, which no preset turns on); leaving Custom first remembers the choices. Selecting Custom from a
    /// preset restores the remembered choices but keeps every level-independent option as it is now.
    /// </summary>
    public void ApplyLevel(ObfuscationLevel level)
    {
        lock (_gate)
        {
            var previous = _settings.Level;
            if (level == ObfuscationLevel.Custom)
            {
                if (previous == ObfuscationLevel.Custom)
                    return;
                if (_customSnapshot is not null)
                    _settings = RestoreCustomChoices(_customSnapshot, _settings);
                _settings.Level = ObfuscationLevel.Custom;
            }
            else
            {
                if (previous == ObfuscationLevel.Custom)
                    CaptureCustomSnapshot();
                _settings.Level = level;
                _settings.ApplyLevel();
                _basePreset = level;
            }

            _dirty = true;
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>A copy of the settings to hand to the engine or write to a file, level included.</summary>
    public ObfySettings ToObfySettings()
    {
        lock (_gate)
            return _settings.Clone();
    }

    /// <summary>
    /// Counts every change to the settings. Read without the lock (as <see cref="InputSession.Revision"/> is), so a caller
    /// that holds a lock of its own may ask without waiting for this session's.
    /// </summary>
    public long Revision => Volatile.Read(ref _revision);

    /// <summary>
    /// <see cref="ToObfySettings"/> and the <see cref="Revision"/> those settings are at, read in one hold. A caller that
    /// works on the copy outside the lock (<see cref="ValidationErrors"/> probes the disk) checks later that the revision is
    /// still the same to know the copy was not overtaken.
    /// </summary>
    public (ObfySettings Settings, long Revision) CaptureSettings()
    {
        lock (_gate)
            return (_settings.Clone(), _revision);
    }

    /// <summary>
    /// Loads a configuration. The whole object is kept (cloned), so values no option edits survive the next
    /// <see cref="ToObfySettings"/>. A Custom configuration becomes the Custom snapshot. A configuration whose level
    /// is a preset but whose preset-governed options are not exactly that preset's becomes Custom (see below); the file
    /// itself is not touched.
    /// </summary>
    /// <param name="configPath">The file it came from, or null when it did not come from a file.</param>
    public void FromObfySettings(ObfySettings settings, string? configPath = null)
    {
        lock (_gate)
        {
            ApplyLoadedLocked(settings, configPath);
            _pendingConfigDrop = null;
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>
    /// Stages a validated dropped configuration while the current settings have unsaved changes, awaiting user
    /// confirmation via <see cref="ConfirmPendingConfigDrop"/> or <see cref="CancelPendingConfigDrop"/>.
    /// </summary>
    public void StagePendingConfigDrop(ObfySettings settings, string path, IReadOnlyList<string> unknownKeys)
    {
        lock (_gate)
        {
            _pendingConfigDrop = new PendingConfigDropState(settings.Clone(), path, unknownKeys.ToArray());
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>
    /// Atomically applies a dropped configuration when the session has no unsaved changes, or stages it for user
    /// confirmation when dirty. Returns <c>true</c> if applied immediately, <c>false</c> if staged.
    /// </summary>
    public bool ApplyOrStageConfigDrop(ObfySettings settings, string path, IReadOnlyList<string> unknownKeys) =>
        ApplyOrStageConfigDrop(settings, path, unknownKeys, publish: true);

    internal bool ApplyOrStageConfigDrop(ObfySettings settings, string path, IReadOnlyList<string> unknownKeys, bool publish)
    {
        bool applied;
        lock (_gate)
        {
            if (_dirty)
            {
                _pendingConfigDrop = new PendingConfigDropState(settings.Clone(), path, unknownKeys.ToArray());
                applied = false;
            }
            else
            {
                ApplyLoadedLocked(settings, path);
                _pendingConfigDrop = null;
                applied = true;
            }

            _revision++;
        }

        if (publish)
            RaiseChanged();
        return applied;
    }

    /// <summary>
    /// Applies the staged dropped configuration and clears the pending prompt. Returns the unknown keys from that
    /// configuration, or <c>null</c> when nothing was staged.
    /// </summary>
    public IReadOnlyList<string>? ConfirmPendingConfigDrop()
    {
        IReadOnlyList<string> unknownKeys;
        lock (_gate)
        {
            if (_pendingConfigDrop is null)
                return null;

            var pending = _pendingConfigDrop;
            _pendingConfigDrop = null;
            ApplyLoadedLocked(pending.Settings, pending.Path);
            unknownKeys = pending.UnknownKeys;
            _revision++;
        }

        RaiseChanged();
        return unknownKeys;
    }

    /// <summary>Discards any staged dropped configuration without modifying the current settings.</summary>
    public void CancelPendingConfigDrop()
    {
        lock (_gate)
        {
            if (_pendingConfigDrop is null)
                return;

            _pendingConfigDrop = null;
            _revision++;
        }

        RaiseChanged();
    }

    /// <summary>Records that the current settings were written to <paramref name="configPath"/>.</summary>
    public void MarkSaved(string configPath) => MarkSavedCore(configPath, expectedRevision: null);

    /// <summary>
    /// Records that the settings captured at <paramref name="expectedRevision"/> were written to
    /// <paramref name="configPath"/>. If the settings changed meanwhile, <c>Dirty</c> and <c>ConfigPath</c> stay untouched.
    /// </summary>
    public void MarkSaved(string configPath, long expectedRevision) => MarkSavedCore(configPath, expectedRevision);

    private void MarkSavedCore(string configPath, long? expectedRevision)
    {
        lock (_gate)
        {
            if (expectedRevision is { } expected && _revision != expected)
                return;

            _configPath = configPath;
            _dirty = false;
            _pendingConfigDrop = null;
            _revision++;
        }

        RaiseChanged();
    }

    private void ApplyLoadedLocked(ObfySettings settings, string? configPath)
    {
        var loaded = settings.Clone();
        ObfyConfigLoader.Normalize(loaded);
        var preset = loaded.Level;

        // The engine re-applies a non-Custom level on every run, overwriting every preset-governed option (packing,
        // incremental cache and virtualization included, which no preset turns on). A file whose options are not
        // exactly its preset's would run as the preset while the screen showed the file's options, so it is Custom,
        // as if the user had edited the options here. The command line treats a configuration file the same way.
        if (preset != ObfuscationLevel.Custom && DiffersFromPreset(loaded, preset))
            loaded.Level = ObfuscationLevel.Custom;

        _settings = loaded;
        _customSnapshot = loaded.Level == ObfuscationLevel.Custom ? loaded.Clone() : null;
        _basePreset = preset == ObfuscationLevel.Custom ? ObfuscationLevel.Standard : preset;
        _configPath = configPath;
        _dirty = false;
    }

    /// <summary>
    /// What is wrong with the settings as they stand (a watermark with no id, a missing signing key, ...): the same list
    /// the snapshot carries, without building the rest of it. A run is blocked while this is not empty.
    /// </summary>
    public IReadOnlyList<ValidationError> ValidationErrors()
    {
        // The key file is probed on disk, which can be slow (a network share): only the values are read under the lock.
        ValidationInput input;
        lock (_gate)
            input = ValidationInput.Of(_settings);

        return Validate(input, _fileExists);
    }

    public string? ConfigPath
    {
        get
        {
            lock (_gate)
                return _configPath;
        }
    }

    public SettingsSnapshot GetSnapshot()
    {
        ValidationInput validation;
        SettingsSnapshot snapshot;
        lock (_gate)
        {
            validation = ValidationInput.Of(_settings);
            snapshot = BuildSnapshotLocked();
        }

        // Validated outside the lock, from the values read in the same hold as the rest of the snapshot.
        return snapshot with { Errors = Validate(validation, _fileExists) };
    }

    /// <summary>The snapshot without its validation errors, which need the disk and so are added outside the lock.</summary>
    private SettingsSnapshot BuildSnapshotLocked()
    {
        var settings = _settings;
        var gated = ProfileGatesIlProtections(settings.RuntimeProfile);
        var reason = gated ? $"Not available for {ProfileDisplayName(settings.RuntimeProfile)}" : null;
        var reference = PresetReference(settings, _basePreset);

        var techniques = Techniques.Select(def => BuildTechnique(def, settings, reference, gated, reason)).ToList();
        return new SettingsSnapshot(
            _revision,
            settings.Level.ToString(),
            LevelSummary(settings.Level),
            techniques,
            [],
            _configPath,
            _dirty,
            settings.RuntimeProfile.ToString(),
            new NameLists(settings.Exclusions.Namespaces.ToArray(), settings.Exclusions.Types.ToArray(), settings.Exclusions.Methods.ToArray()),
            new NameLists(settings.Inclusions.Namespaces.ToArray(), settings.Inclusions.Types.ToArray(), settings.Inclusions.Methods.ToArray()),
            new SettingsChoices(
                Enum.GetNames<ObfuscationLevel>(),
                Enum.GetNames<EncryptionAlgorithm>(),
                Enum.GetNames<ControlFlowMode>(),
                Enum.GetNames<NamingMode>(),
                Enum.GetNames<RuntimeProfile>(),
                PackingRids,
                Enum.GetNames<NativeOffloadAbi>()),
            _pendingConfigDrop is not null);
    }

    private static readonly string[] PackingRids = ["win-x64", "win-arm64", "linux-x64", "osx-arm64", "portable"];

    /// <summary>A preset-governed option changed: the level is now Custom, and the choices are remembered.</summary>
    private void MarkCustom()
    {
        _settings.Level = ObfuscationLevel.Custom;
        CaptureCustomSnapshot();
    }

    private void CaptureCustomSnapshot()
    {
        var snapshot = _settings.Clone();
        snapshot.Level = ObfuscationLevel.Custom;
        _customSnapshot = snapshot;
    }

    /// <summary>
    /// The remembered choices with the current level-independent options laid over them, so selecting Custom never
    /// reverts the profile, watermark, signing, packing target (rid), merge, embedding or the name lists.
    /// Packing, incremental cache and virtualization are governed, not level-independent: they come back with the snapshot.
    /// </summary>
    private static ObfySettings RestoreCustomChoices(ObfySettings snapshot, ObfySettings current)
    {
        var restored = snapshot.Clone();
        restored.PostBuildEnabled = current.PostBuildEnabled;
        restored.RuntimeProfile = current.RuntimeProfile;
        restored.Reproducible = current.Reproducible;
        restored.Seed = current.Seed;
        restored.SymbolRenaming.AutoDetectFrameworks = current.SymbolRenaming.AutoDetectFrameworks;
        restored.SymbolRenaming.PreserveInternalsVisibleTo = current.SymbolRenaming.PreserveInternalsVisibleTo;
        CopyProperties(current.Signing, restored.Signing);
        restored.Packing.Rid = current.Packing.Rid; // packing.enabled is governed and comes back with the snapshot
        CopyProperties(current.AssemblyMerge, restored.AssemblyMerge);
        CopyProperties(current.DependencyEmbedding, restored.DependencyEmbedding);
        CopyProperties(current.Watermark, restored.Watermark);
        CopyProperties(current.Exclusions, restored.Exclusions);
        CopyProperties(current.Inclusions, restored.Inclusions);
        return restored;
    }

    private static void CopyProperties<T>(T from, T to) where T : class
    {
        foreach (var property in typeof(T).GetProperties())
        {
            if (!property.CanRead || !property.CanWrite)
                continue;
            var value = property.GetValue(from);
            property.SetValue(to, value is List<string> list ? new List<string>(list) : value);
        }
    }

    /// <summary>The settings with <paramref name="preset"/> applied: what a run of that level would use.</summary>
    private static ObfySettings PresetReference(ObfySettings settings, ObfuscationLevel preset)
    {
        var reference = settings.Clone();
        reference.Level = preset;
        reference.ApplyLevel();
        return reference;
    }

    /// <summary>One rule for "this option is not what the preset gives": the Changed badge and the config load use it.</summary>
    private static bool DiffersFromReference(SettingField field, ObfySettings settings, ObfySettings reference) =>
        !field.LevelIndependent && !field.SameValue(settings, reference);

    private static bool DiffersFromPreset(ObfySettings settings, ObfuscationLevel preset)
    {
        var reference = PresetReference(settings, preset);
        return SettingFields.All.Any(f => DiffersFromReference(f, settings, reference));
    }

    private static TechniqueState BuildTechnique(TechniqueDef def, ObfySettings settings, ObfySettings reference, bool gated, string? reason)
    {
        var fields = SettingFields.All.Where(f => f.Group == def.Id).ToList();
        var options = new Dictionary<string, object?>();
        foreach (var field in fields.Where(f => f.Name != "enabled"))
            options[field.Name] = field.Read(settings);

        var enabled = fields.FirstOrDefault(f => f.Name == "enabled")?.Read(settings) is true
            // metadataRemoval has no switch of its own: it is on while any of its options is.
            || (def.Id == "metadataRemoval" && options.Values.Any(v => v is true));

        var unavailable = def.GatedByProfile && gated;
        var differs = fields.Any(f => DiffersFromReference(f, settings, reference));
        return new TechniqueState(def.Id, enabled, !unavailable, unavailable ? reason : null, differs, options);
    }

    /// <summary>The values <see cref="Validate"/> reads, copied under the lock so the checks (one of them a disk probe) run outside it.</summary>
    private sealed record ValidationInput(
        bool WatermarkEnabled,
        string? WatermarkId,
        bool SigningEnabled,
        string? KeyFile,
        string? PasswordEnvironmentVariable,
        bool PackingEnabled,
        bool PackingRidValid)
    {
        public static ValidationInput Of(ObfySettings settings) => new(
            settings.Watermark.Enabled,
            settings.Watermark.Id,
            settings.Signing.Enabled,
            settings.Signing.KeyFile,
            settings.Signing.PasswordEnvironmentVariable,
            settings.Packing.Enabled,
            settings.Packing.IsNative || settings.Packing.IsPortable);
    }

    private static IReadOnlyList<ValidationError> Validate(ValidationInput settings, Func<string, bool> fileExists)
    {
        var errors = new List<ValidationError>();

        if (settings.WatermarkEnabled && string.IsNullOrWhiteSpace(settings.WatermarkId))
            errors.Add(new ValidationError("watermark.id", "Watermark is enabled but no id was specified."));

        if (settings.SigningEnabled)
        {
            var keyFile = settings.KeyFile;
            if (string.IsNullOrWhiteSpace(keyFile))
            {
                errors.Add(new ValidationError("signing.keyFile", "Signing is enabled but no key file was specified."));
            }
            else
            {
                if (!fileExists(keyFile))
                    errors.Add(new ValidationError("signing.keyFile", $"The key file was not found: {keyFile}"));
                if ((keyFile.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || keyFile.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
                    && string.IsNullOrWhiteSpace(settings.PasswordEnvironmentVariable))
                    errors.Add(new ValidationError(
                        "signing.passwordEnvironmentVariable",
                        "PFX signing needs the name of an environment variable that holds the password."));
            }
        }

        if (settings.PackingEnabled && !settings.PackingRidValid)
            errors.Add(new ValidationError("packing.rid", "The packing target must be win-x64, win-arm64, linux-x64, osx-arm64, or portable."));

        return errors;
    }

    private static bool ProfileGatesIlProtections(RuntimeProfile profile) =>
        profile is RuntimeProfile.NativeAot or RuntimeProfile.UnityIl2Cpp or RuntimeProfile.BlazorWasm;

    private static string ProfileDisplayName(RuntimeProfile profile) => profile switch
    {
        RuntimeProfile.NativeAot => "NativeAOT",
        RuntimeProfile.UnityIl2Cpp => "Unity IL2CPP",
        RuntimeProfile.BlazorWasm => "Blazor WebAssembly",
        _ => "Default"
    };

    private static string LevelSummary(ObfuscationLevel level) => level switch
    {
        ObfuscationLevel.Minimal => "Rename symbols and strip debug information.",
        ObfuscationLevel.Standard => "Rename symbols, encrypt strings, and strip metadata.",
        ObfuscationLevel.Aggressive => "All protections at high intensity.",
        _ => "Your technique choices. Select a preset to replace them, then choose Custom to restore this set."
    };

    private sealed record TechniqueDef(string Id, bool GatedByProfile = false);

    private sealed record PendingConfigDropState(
        ObfySettings Settings,
        string Path,
        IReadOnlyList<string> UnknownKeys);
}
