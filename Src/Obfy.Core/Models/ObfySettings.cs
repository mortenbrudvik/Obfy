using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Obfy.Core.Models;

/// <summary>
/// Root configuration for Obfy obfuscation settings.
/// </summary>
public class ObfySettings
{
    /// <summary>
    /// Global obfuscation level preset.
    /// </summary>
    public ObfuscationLevel Level { get; set; } = ObfuscationLevel.Standard;

    /// <summary>
    /// String encryption settings.
    /// </summary>
    public StringEncryptionSettings StringEncryption { get; init; } = new();

    /// <summary>
    /// Control flow obfuscation settings.
    /// </summary>
    public ControlFlowSettings ControlFlow { get; init; } = new();

    /// <summary>
    /// Symbol renaming settings.
    /// </summary>
    public SymbolRenamingSettings SymbolRenaming { get; init; } = new();

    /// <summary>
    /// Anti-debugging and anti-tampering settings.
    /// </summary>
    public ProtectionSettings Protection { get; init; } = new();

    /// <summary>
    /// Metadata removal settings.
    /// </summary>
    public MetadataSettings Metadata { get; init; } = new();

    /// <summary>
    /// Resource encryption settings.
    /// </summary>
    public ResourceEncryptionSettings ResourceEncryption { get; init; } = new();

    /// <summary>
    /// Constant (numeric) encryption settings.
    /// </summary>
    public ConstantEncryptionSettings ConstantEncryption { get; init; } = new();

    /// <summary>
    /// Assembly merging settings.
    /// </summary>
    public AssemblyMergeSettings AssemblyMerge { get; init; } = new();

    /// <summary>
    /// Embed referenced assemblies as resources and load them via AssemblyResolve.
    /// </summary>
    public DependencyEmbeddingSettings DependencyEmbedding { get; init; } = new();

    /// <summary>
    /// Embed a build/customer identifier in the output assembly.
    /// Requires <c>watermark.enabled</c> and a non-whitespace <c>watermark.id</c>.
    /// </summary>
    public WatermarkSettings Watermark { get; init; } = new();

    /// <summary>
    /// Skip re-obfuscation when the input and settings have not changed (CI cache).
    /// </summary>
    public IncrementalSettings Incremental { get; init; } = new();

    /// <summary>
    /// Replace selected method bodies with a custom bytecode interpreter.
    /// </summary>
    public VirtualizationSettings Virtualization { get; init; } = new();

    /// <summary>
    /// After save, emit a native CLR-host stub (<c>win-x64</c>, <c>win-arm64</c>, <c>linux-x64</c>,
    /// or <c>osx-arm64</c>) with an AES-256-GCM encrypted overlay (framework-dependent or
    /// <c>selfContained</c>), or a <c>portable</c> sibling <c>{name}.launcher.exe</c>.
    /// Requires an entry point.
    /// </summary>
    public PackingSettings Packing { get; init; } = new();

    /// <summary>
    /// Exclusion rules (types, methods, namespaces to skip).
    /// </summary>
    public ExclusionRules Exclusions { get; init; } = new();

    /// <summary>
    /// Optional allow-list. Empty lists mean no allow-list. When any pattern is set, only matching
    /// namespaces, types, or methods are candidates for renaming, control flow, strings, and constants
    /// (exclusions still apply). Method-only lists still visit types that contain a matching method.
    /// </summary>
    public InclusionRules Inclusions { get; init; } = new();

    /// <summary>
    /// Whether post-build obfuscation is enabled. Nothing in Obfy reads this value; it stays so that existing
    /// configuration files that set it still load.
    /// </summary>
    public bool PostBuildEnabled { get; set; } = false;

    /// <summary>
    /// Target runtime. NativeAOT, Unity IL2CPP, and Blazor WASM disable
    /// <c>unmanagedStrings</c>, <c>methodEncryption</c> (including <c>lazyMethodEncryption</c>),
    /// <c>jitHookMethodEncryption</c>, <c>antiDump</c>, <c>antiMetadataAnalysis</c>,
    /// <c>nativeOffload</c>, <c>antiTamper</c>, <c>dependencyEmbedding</c>, and <c>packing</c>
    /// (including <c>selfContained</c>). <c>antiDebug</c> (and <c>antiDebugStealth</c> when enabled)
    /// stays on without kernel32 P/Invoke, and <c>virtualization</c> stays enabled via
    /// reflection-free static IL dispatch. Unity IL2CPP and Blazor WASM also disable
    /// <c>rewriteXaml</c> (NativeAOT warns that <c>.xbf</c> is not rewritten).
    /// The pipeline emits report warnings when it turns features off.
    /// </summary>
    public RuntimeProfile RuntimeProfile { get; set; } = RuntimeProfile.Default;

    /// <summary>
    /// Strong-name re-signing after obfuscation.
    /// </summary>
    public SigningSettings Signing { get; init; } = new();

    /// <summary>
    /// Opt-in offline RSA-3072 software licensing enforcement (<c>Obfy.Licensing</c> / <c>[ObfyRequireLicense]</c>).
    /// </summary>
    public LicensingSettings Licensing { get; init; } = new();

    /// <summary>
    /// When <see langword="true"/>, replaces per-run CSPRNG randomness, PE timestamps, and MVIDs with a
    /// deterministic SHA-256-CTR stream derived from <see cref="Seed"/> (or from the input content SHA-256
    /// when <see cref="Seed"/> is omitted) so repeated builds produce byte-for-byte identical outputs.
    /// </summary>
    public bool Reproducible { get; set; } = false;

    /// <summary>
    /// Optional explicit seed string for <see cref="Reproducible"/> builds (e.g. a commit SHA or release tag).
    /// Setting a non-whitespace seed automatically activates deterministic reproducible mode.
    /// </summary>
    public string? Seed { get; set; }

    /// <summary>
    /// Creates a settings instance for the specified level.
    /// </summary>
    public static ObfySettings ForLevel(ObfuscationLevel level)
    {
        var settings = new ObfySettings { Level = level };
        settings.ApplyLevel();
        return settings;
    }

    /// <summary>
    /// Deep-copies this instance so callers can hand settings to the service without having
    /// <see cref="ApplyLevel"/> mutate their object.
    /// </summary>
    public ObfySettings Clone() => new()
    {
        Level = Level,
        StringEncryption = StringEncryption?.Clone()!,
        ControlFlow = ControlFlow?.Clone()!,
        SymbolRenaming = SymbolRenaming?.Clone()!,
        Protection = Protection?.Clone()!,
        Metadata = Metadata?.Clone()!,
        ResourceEncryption = ResourceEncryption?.Clone()!,
        ConstantEncryption = ConstantEncryption?.Clone()!,
        AssemblyMerge = AssemblyMerge?.Clone()!,
        DependencyEmbedding = DependencyEmbedding?.Clone()!,
        Watermark = Watermark?.Clone()!,
        Incremental = Incremental?.Clone()!,
        Virtualization = Virtualization?.Clone()!,
        Packing = Packing?.Clone()!,
        Exclusions = Exclusions?.Clone()!,
        Inclusions = Inclusions?.Clone()!,
        PostBuildEnabled = PostBuildEnabled,
        RuntimeProfile = RuntimeProfile,
        Signing = Signing?.Clone()!,
        Licensing = Licensing?.Clone()!,
        Reproducible = Reproducible,
        Seed = Seed
    };

    internal static List<string> CloneList(List<string>? source) =>
        source is null ? null! : new List<string>(source);

    /// <summary>
    /// Applies the preset's protection flags for Minimal/Standard/Aggressive. Custom is a no-op.
    /// Nested options not listed in the preset (algorithms, naming, exclusions, watermark, …)
    /// are left as-is.
    /// </summary>
    public void ApplyLevel()
    {
        if (Level == ObfuscationLevel.Custom)
            return;

        ValidateNonNullSections(GetPresetSections());

        switch (Level)
        {
            // Each non-Custom branch assigns enabled bits, intensity, CF mode → Switch, XOR
            // constants, metadata/debug, virtualization/packing/incremental off, Opt-in advanced
            // flags off, and clears ProxyExternalCalls when ReferenceProxy is turned off. Other
            // nested settings (string/resource algorithms, naming mode, PreservePublicApi,
            // PreserveXaml, junk counts, include/exclude patterns, RuntimeProfile, Signing,
            // Watermark, DependencyEmbedding, AddDecoyAttributes) keep their prior or default values.
            case ObfuscationLevel.Minimal:
                ApplySharedPresetFlags(
                    stringEncryption: false,
                    controlFlow: false,
                    intensity: 50,
                    removeAttributes: false,
                    antiDebug: false,
                    antiTamper: false,
                    antiDecompiler: false,
                    antiDump: false,
                    referenceProxy: false,
                    methodEncryption: false,
                    resourceEncryption: false,
                    constantEncryption: false);
                break;

            case ObfuscationLevel.Standard:
                ApplySharedPresetFlags(
                    stringEncryption: true,
                    controlFlow: false,
                    intensity: 50,
                    removeAttributes: true,
                    antiDebug: false,
                    antiTamper: false,
                    antiDecompiler: false,
                    antiDump: false,
                    referenceProxy: false,
                    methodEncryption: false,
                    resourceEncryption: false,
                    constantEncryption: false);
                break;

            case ObfuscationLevel.Aggressive:
                ApplySharedPresetFlags(
                    stringEncryption: true,
                    controlFlow: true,
                    intensity: 80,
                    removeAttributes: true,
                    antiDebug: true,
                    antiTamper: true,
                    antiDecompiler: true,
                    antiDump: true,
                    referenceProxy: true,
                    methodEncryption: true,
                    resourceEncryption: true,
                    constantEncryption: true);
                break;

            case ObfuscationLevel.Custom:
                // Use individual settings as-is
                break;
        }
    }

    private void ApplySharedPresetFlags(
        bool stringEncryption,
        bool controlFlow,
        int intensity,
        bool removeAttributes,
        bool antiDebug,
        bool antiTamper,
        bool antiDecompiler,
        bool antiDump,
        bool referenceProxy,
        bool methodEncryption,
        bool resourceEncryption,
        bool constantEncryption)
    {
        StringEncryption.Enabled = stringEncryption;
        StringEncryption.InlineStrings = false;
        StringEncryption.CacheStrings = true;
        StringEncryption.UnmanagedStrings = false;
        ControlFlow.Enabled = controlFlow;
        ControlFlow.Mode = ControlFlowMode.Switch;
        ControlFlow.Intensity = intensity;
        ControlFlow.OutlineMethods = false;
        SymbolRenaming.Enabled = true;
        SymbolRenaming.OverloadInduction = false;
        SymbolRenaming.RenameEntryPoint = false;
        SymbolRenaming.RenameInternalVirtuals = false;
        SymbolRenaming.RewriteXaml = false;
        Protection.AntiDebug = antiDebug;
        Protection.AntiDebugStealth = false;
        Protection.AntiTamper.Enabled = antiTamper;
        Protection.AntiTamper.VerifyInMemoryIl = false;
        Protection.AntiDecompiler.Enabled = antiDecompiler;
        Protection.AntiDump = antiDump;
        Protection.ReferenceProxy = referenceProxy;
        Protection.ProxyExternalCalls = false;
        Protection.MethodEncryption = methodEncryption;
        Protection.LazyMethodEncryption = false;
        Protection.JitHookMethodEncryption = false;
        Protection.AntiMetadataAnalysis = false;
        Protection.NativeOffload = false;
        Protection.NativeOffloadAbi = NativeOffloadAbi.All;
        Protection.NativeOffloadTargetMode = ProtectionTargetMode.All;
        Protection.MethodEncryptionTargetMode = ProtectionTargetMode.All;
        Protection.Rasp.DebugCallback = null;
        Protection.Rasp.TamperCallback = null;
        Protection.Rasp.ExpirationCallback = null;
        Protection.Rasp.ExpirationWarningCallback = null;
        Protection.Rasp.SuppressDefaultAction = false;
        Protection.Rasp.ExpirationDateUtc = null;
        Protection.Rasp.ExpirationWarningDays = 0;
        Protection.Rasp.CheckExpirationAtEntryPoint = true;
        Protection.Rasp.CheckExpirationAtModuleInitializer = true;
        Protection.Rasp.CheckClockRollback = true;
        Protection.Rasp.EnableMobileRasp = false;
        Metadata.RemoveDebugInfo = true;
        Metadata.RemoveAttributes = removeAttributes;
        Metadata.StripAssemblyMetadata = false;
        Metadata.StripParameterNames = false;
        Metadata.PruneUnusedMetadata = false;
        Metadata.StripNullabilityAttributes = false;
        Metadata.EmitPrivatePdb = false;
        Metadata.PrivatePdbDirectory = null;
        Metadata.StripObfyAttributes = true;
        ResourceEncryption.Enabled = resourceEncryption;
        ConstantEncryption.Enabled = constantEncryption;
        ConstantEncryption.Algorithm = EncryptionAlgorithm.Xor;
        ConstantEncryption.EnableMbaExpressions = false;
        Virtualization.Enabled = false;
        Virtualization.VmInstances = 1;
        Virtualization.NativeVm = false;
        Virtualization.TargetMode = ProtectionTargetMode.All;
        Packing.Enabled = false;
        Packing.HostPath = null;
        Packing.SelfContained = false;
        Packing.SingleFileBundle = false;
        Packing.PolymorphicKeySchedule = false;
        Packing.RuntimeRoot = null;
        Incremental.Enabled = false;
    }

    /// <summary>
    /// Validates the range-constrained settings, throwing <see cref="ValidationException"/> if any
    /// value is out of its declared range. DataAnnotations attributes are not enforced automatically,
    /// so this must be called explicitly before the settings are used.
    /// </summary>
    public void Validate()
    {
        Validator.ValidateObject(this, new ValidationContext(this), validateAllProperties: true);
        ValidateNonNullSections();
        foreach (var (instance, _) in GetSections())
            Validator.ValidateObject(instance!, new ValidationContext(instance!), validateAllProperties: true);
        if (!Packing.IsNative && !Packing.IsPortable)
            throw new ValidationException("packing.rid must be win-x64, win-arm64, linux-x64, osx-arm64, or portable.");

        NormalizeNullLists();

        if (Signing.Enabled)
        {
            var keyFile = Signing.KeyFile;
            if (string.IsNullOrWhiteSpace(keyFile))
            {
                throw new ValidationException("Signing is enabled but no key file was specified.");
            }

            if ((keyFile.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
                 keyFile.EndsWith(".p12", StringComparison.OrdinalIgnoreCase)) &&
                string.IsNullOrWhiteSpace(Signing.PasswordEnvironmentVariable))
            {
                throw new ValidationException(
                    "PFX signing requires Signing.PasswordEnvironmentVariable to name an environment variable that holds the password.");
            }
        }

        if (Watermark.Enabled && string.IsNullOrWhiteSpace(Watermark.Id))
        {
            throw new ValidationException("Watermark is enabled but no id was specified.");
        }

        if (!string.IsNullOrWhiteSpace(Protection.Rasp.ExpirationDateUtc) &&
            !RaspSettings.TryParseExpirationDateUtc(Protection.Rasp.ExpirationDateUtc, out _))
        {
            throw new ValidationException(
                "protection.rasp.expirationDateUtc must be a valid ISO-8601 UTC date or timestamp (e.g. '2027-01-31' or '2027-01-31T23:59:59Z').");
        }
    }

    /// <summary>
    /// Rejects null nested sections and normalizes null list properties to empty lists so cache key
    /// computation matches <see cref="Validate"/> without throwing <see cref="NullReferenceException"/>.
    /// </summary>
    internal void ValidateAndNormalizeForKey()
    {
        ValidateNonNullSections();
        NormalizeNullLists();
    }

    internal void ValidateNonNullSections() => ValidateNonNullSections(GetSections());

    private static void ValidateNonNullSections(IEnumerable<(object? Instance, string Name)> sections)
    {
        foreach (var (instance, name) in sections)
        {
            if (instance is null)
                throw new ValidationException($"Settings section '{name}' cannot be null.");
        }
    }

    internal void NormalizeNullLists()
    {
        Inclusions.Namespaces ??= new();
        Inclusions.Types ??= new();
        Inclusions.Methods ??= new();
        Exclusions.Namespaces ??= new();
        Exclusions.Types ??= new();
        Exclusions.Methods ??= new();
        Exclusions.Attributes ??= new();
        ResourceEncryption.IncludePatterns ??= new();
        ResourceEncryption.ExcludePatterns ??= new();
        AssemblyMerge.SearchDirectories ??= new();
        AssemblyMerge.ExcludePatterns ??= new();
        DependencyEmbedding.IncludePatterns ??= new();
        DependencyEmbedding.ExcludePatterns ??= new();
    }

    private (object? Instance, string Name)[] GetPresetSections() =>
    [
        (StringEncryption, nameof(StringEncryption)),
        (ControlFlow, nameof(ControlFlow)),
        (SymbolRenaming, nameof(SymbolRenaming)),
        (Protection, nameof(Protection)),
        (Protection?.AntiTamper, $"{nameof(Protection)}.{nameof(Protection.AntiTamper)}"),
        (Protection?.AntiDecompiler, $"{nameof(Protection)}.{nameof(Protection.AntiDecompiler)}"),
        (Protection?.Rasp, $"{nameof(Protection)}.{nameof(Protection.Rasp)}"),
        (Metadata, nameof(Metadata)),
        (ResourceEncryption, nameof(ResourceEncryption)),
        (ConstantEncryption, nameof(ConstantEncryption)),
        (Incremental, nameof(Incremental)),
        (Virtualization, nameof(Virtualization)),
        (Packing, nameof(Packing)),
    ];

    private IEnumerable<(object? Instance, string Name)> GetSections() =>
    [
        .. GetPresetSections(),
        (AssemblyMerge, nameof(AssemblyMerge)),
        (DependencyEmbedding, nameof(DependencyEmbedding)),
        (Exclusions, nameof(Exclusions)),
        (Inclusions, nameof(Inclusions)),
        (Signing, nameof(Signing)),
        (Watermark, nameof(Watermark)),
    ];
}

/// <summary>
/// Settings for string encryption obfuscation.
/// </summary>
public class StringEncryptionSettings
{
    /// <summary>
    /// Whether string encryption is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The encryption algorithm to use.
    /// </summary>
    public EncryptionAlgorithm Algorithm { get; set; } = EncryptionAlgorithm.Aes256;

    /// <summary>
    /// Whether to encrypt constant strings in code.
    /// </summary>
    public bool EncryptConstantStrings { get; set; } = true;

    /// <summary>
    /// Whether to encrypt embedded resource strings.
    /// </summary>
    public bool EncryptResourceStrings { get; set; } = true;

    /// <summary>
    /// Minimum string length to encrypt (shorter strings are ignored).
    /// </summary>
    [Range(1, 100)]
    public int MinStringLength { get; set; } = 3;

    /// <summary>
    /// Whether to decode strings via distributed per-string inline <c>char[]</c> decoder helpers
    /// instead of a central cipher table or <c>Aes</c>. Compatible with all runtime profiles.
    /// </summary>
    public bool InlineStrings { get; set; } = false;

    /// <summary>
    /// Whether decrypted strings are cached in an in-memory <c>string[]</c> table after first use.
    /// Set to <c>false</c> to avoid retaining a global plaintext string cache in memory.
    /// </summary>
    public bool CacheStrings { get; set; } = true;

    /// <summary>
    /// Whether to pack encrypted strings into a static <c>HasFieldRVA</c> blob and materialize
    /// them on stack memory via unmanaged <c>sbyte*</c>/<c>char*</c> <c>string</c> constructors,
    /// bypassing <c>ldstr</c>, <c>#US</c> heap entries, and central <c>byte[][]</c>/<c>Aes</c> tables.
    /// Available on <see cref="RuntimeProfile.Default"/> only.
    /// </summary>
    public bool UnmanagedStrings { get; set; } = false;

    public StringEncryptionSettings Clone() => new()
    {
        Enabled = Enabled,
        Algorithm = Algorithm,
        EncryptConstantStrings = EncryptConstantStrings,
        EncryptResourceStrings = EncryptResourceStrings,
        MinStringLength = MinStringLength,
        InlineStrings = InlineStrings,
        CacheStrings = CacheStrings,
        UnmanagedStrings = UnmanagedStrings
    };
}

/// <summary>
/// Encryption algorithms for string encryption.
/// </summary>
public enum EncryptionAlgorithm
{
    /// <summary>
    /// XOR encryption with key rotation.
    /// </summary>
    [System.ComponentModel.Description("XOR")]
    Xor,

    /// <summary>
    /// AES-256 encryption.
    /// </summary>
    [System.ComponentModel.Description("AES-256")]
    Aes256
}

/// <summary>
/// Settings for control flow obfuscation.
/// </summary>
public class ControlFlowSettings
{
    /// <summary>
    /// Whether control flow obfuscation is enabled.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// The control flow obfuscation mode.
    /// </summary>
    public ControlFlowMode Mode { get; set; } = ControlFlowMode.Switch;

    /// <summary>
    /// Obfuscation intensity (0-100). Higher values create more complex control flow.
    /// </summary>
    [Range(0, 100)]
    public int Intensity { get; set; } = 50;

    /// <summary>
    /// Whether to outline eligible self-contained basic-block slices into <c>[NoInlining]</c>
    /// helper methods with XOR-encoded <c>Int32</c> call trampolines.
    /// </summary>
    public bool OutlineMethods { get; set; } = false;

    public ControlFlowSettings Clone() => new()
    {
        Enabled = Enabled,
        Mode = Mode,
        Intensity = Intensity,
        OutlineMethods = OutlineMethods
    };
}

/// <summary>
/// Control flow obfuscation modes.
/// </summary>
public enum ControlFlowMode
{
    /// <summary>
    /// Convert linear code to switch-based state machine.
    /// </summary>
    [System.ComponentModel.Description("Switch flattening")]
    Switch,

    /// <summary>
    /// Insert opaque predicates (always-true/false conditions).
    /// </summary>
    [System.ComponentModel.Description("Opaque predicates")]
    OpaquePredicate,

    /// <summary>
    /// Combine switch flattening with opaque predicates.
    /// </summary>
    [System.ComponentModel.Description("Combined")]
    Combined
}

/// <summary>
/// Settings for symbol renaming obfuscation.
/// </summary>
public class SymbolRenamingSettings
{
    /// <summary>
    /// Whether symbol renaming is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The naming mode for renamed symbols.
    /// </summary>
    public NamingMode Mode { get; set; } = NamingMode.Unreadable;

    /// <summary>
    /// Whether to rename types (classes, structs, enums).
    /// </summary>
    public bool RenameTypes { get; set; } = true;

    /// <summary>
    /// Whether to rename methods.
    /// </summary>
    public bool RenameMethods { get; set; } = true;

    /// <summary>
    /// Whether to rename properties.
    /// </summary>
    public bool RenameProperties { get; set; } = true;

    /// <summary>
    /// Whether to rename fields.
    /// </summary>
    public bool RenameFields { get; set; } = true;

    /// <summary>
    /// Whether to rename parameters.
    /// </summary>
    public bool RenameParameters { get; set; } = true;

    /// <summary>
    /// Whether to rename events (and their add_/remove_ accessors).
    /// </summary>
    public bool RenameEvents { get; set; } = true;

    /// <summary>
    /// Whether to rename namespaces. Public namespaces are kept when PreservePublicApi is set.
    /// </summary>
    public bool RenameNamespaces { get; set; } = true;

    /// <summary>
    /// Whether to preserve public API names (types and members with public visibility).
    /// </summary>
    public bool PreservePublicApi { get; set; } = false;

    /// <summary>
    /// Preserve public instance properties on types that look XAML-bindable: name ends with
    /// ViewModel/View, implements INotifyPropertyChanged, declares DependencyProperty fields,
    /// or has a resolvable base whose name contains DependencyObject. Framework WPF bases often
    /// fail to resolve, so prefer the *ViewModel suffix. Off by default; Desktop wizard / Settings
    /// panel can turn it on.
    /// </summary>
    public bool PreserveXaml { get; set; } = false;

    /// <summary>
    /// Whether to reuse obfuscated method names across methods with distinct parameter signatures
    /// (overload induction) within the same declaring type.
    /// </summary>
    public bool OverloadInduction { get; set; } = false;

    /// <summary>
    /// Whether to rename the assembly entry point method and its declaring type (when not
    /// preserved by <see cref="PreservePublicApi"/> or exclusions). The CLR binds the entry point
    /// by metadata token rather than name.
    /// </summary>
    public bool RenameEntryPoint { get; set; } = false;

    /// <summary>
    /// Whether to cohesively rename internal virtual, override, and interface method families that
    /// have no external or unresolved base/interface links.
    /// </summary>
    public bool RenameInternalVirtuals { get; set; } = false;

    /// <summary>
    /// Whether to rewrite compiled WPF BAML (<c>*.g.resources</c>) and embedded <c>.xaml</c>
    /// resources plus matching <c>DependencyProperty</c>, <c>EventManager</c>, and
    /// <c>INotifyPropertyChanged</c> IL string literals to follow renamed symbols instead of
    /// preserving XAML-referenced names.
    /// </summary>
    public bool RewriteXaml { get; set; } = false;

    /// <summary>
    /// Automatically detect well-known .NET frameworks (EF Core, ASP.NET Core MVC/Web API,
    /// SignalR, Serialization/RPC, MediatR, AutoMapper, Orleans, LINQ expression trees, and
    /// Avalonia UI) and apply rename-only preservation to framework-bound types and members
    /// while leaving method bodies eligible for all other protections.
    /// </summary>
    public bool AutoDetectFrameworks { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), preserves friend-visible (<c>internal</c>,
    /// <c>protected internal</c>, <c>private protected</c>) types and members in assemblies that declare
    /// <c>[assembly: InternalsVisibleTo("...")]</c> for a friend assembly outside the current obfuscation set.
    /// Friend assemblies inside the same closed set (<c>.sln</c>/<c>.slnx</c> or multi-assembly closed set)
    /// are rewritten cohesively so internal symbols remain renamable when all friends are in-set.
    /// </summary>
    public bool PreserveInternalsVisibleTo { get; set; } = true;

    public SymbolRenamingSettings Clone() => new()
    {
        Enabled = Enabled,
        Mode = Mode,
        RenameTypes = RenameTypes,
        RenameMethods = RenameMethods,
        RenameProperties = RenameProperties,
        RenameFields = RenameFields,
        RenameParameters = RenameParameters,
        RenameEvents = RenameEvents,
        RenameNamespaces = RenameNamespaces,
        PreservePublicApi = PreservePublicApi,
        PreserveXaml = PreserveXaml,
        OverloadInduction = OverloadInduction,
        RenameEntryPoint = RenameEntryPoint,
        RenameInternalVirtuals = RenameInternalVirtuals,
        RewriteXaml = RewriteXaml,
        AutoDetectFrameworks = AutoDetectFrameworks,
        PreserveInternalsVisibleTo = PreserveInternalsVisibleTo
    };
}

/// <summary>
/// Naming modes for symbol renaming.
/// </summary>
public enum NamingMode
{
    /// <summary>
    /// Generate unreadable names using non-printable or confusing characters.
    /// </summary>
    [System.ComponentModel.Description("Unreadable")]
    Unreadable,

    /// <summary>
    /// Generate sequential names (a, b, c, aa, ab, etc.).
    /// </summary>
    [System.ComponentModel.Description("Sequential")]
    Sequential,

    /// <summary>
    /// Generate hash-based names from original names.
    /// </summary>
    [System.ComponentModel.Description("Hash")]
    Hash,

    /// <summary>
    /// Generate random alphanumeric names.
    /// </summary>
    [System.ComponentModel.Description("Random")]
    Random
}

/// <summary>
/// Settings for anti-debugging and anti-tampering protection.
/// </summary>
public class ProtectionSettings
{
    /// <summary>
    /// Whether to inject anti-debugging checks. Stays on for NativeAOT / Unity IL2CPP / Blazor WASM
    /// but those profiles omit kernel32 P/Invoke (managed <c>Debugger</c> / TickCount only).
    /// </summary>
    public bool AntiDebug { get; set; } = false;

    /// <summary>
    /// When <see cref="AntiDebug"/> is enabled, replaces conspicuous immediate
    /// <c>Environment.Exit</c> / <c>Environment.FailFast</c> termination with delayed stealth tainting
    /// (<c>_tainted</c> + delayed <see cref="InvalidOperationException"/>) and silently corrupts
    /// the <c>&lt;AntiTamper&gt;</c> integrity-bridge key when <see cref="AntiTamper"/> is active.
    /// </summary>
    public bool AntiDebugStealth { get; set; } = false;

    /// <summary>
    /// Anti-tamper detection settings.
    /// </summary>
    public AntiTamperSettings AntiTamper { get; set; } = new();

    /// <summary>
    /// Anti-decompiler protection settings.
    /// </summary>
    public AntiDecompilerSettings AntiDecompiler { get; set; } = new();

    /// <summary>
    /// Whether to inject anti-dump protection (in-memory PE header wipe and atomic return-0 patch of
    /// <c>dbghelp!MiniDumpWriteDump</c> and already-loaded <c>dbgcore!MiniDumpWriteDump</c> on
    /// Windows X86/X64/ARM64). External dumpers are unaffected. Gated off for
    /// NativeAOT / Unity IL2CPP / Blazor WASM.
    /// </summary>
    public bool AntiDump { get; set; } = false;

    /// <summary>
    /// Whether to hide method call targets behind proxy methods.
    /// </summary>
    public bool ReferenceProxy { get; set; } = false;

    /// <summary>
    /// When reference proxy is on, also proxy selected out-of-module calls (BCL and third-party).
    /// Ignored unless <see cref="ReferenceProxy"/> is true. Off by default; in-module calls are still proxied.
    /// Skips compiler and interop types (including nested types), pointers, by-refs, generics, varargs and
    /// constructors. A known value-type instance call is proxied by reference; an unknown receiver, and
    /// <c>callvirt</c> on a value type, stays direct.
    /// </summary>
    public bool ProxyExternalCalls { get; set; } = false;

    /// <summary>
    /// Whether to encrypt method IL and metadata in the PE using a CSPRNG ARX stream cipher and
    /// decrypt them at runtime via <c>VirtualProtect</c> (Windows). Supports optional
    /// <see cref="LazyMethodEncryption"/> and <see cref="JitHookMethodEncryption"/>.
    /// </summary>
    public bool MethodEncryption { get; set; } = false;

    /// <summary>
    /// When <see cref="MethodEncryption"/> is enabled, decrypt each type's encrypted method bodies
    /// lazily on first use in that type's static constructor (<c>.cctor</c>) instead of decrypting
    /// all methods at module load.
    /// </summary>
    public bool LazyMethodEncryption { get; set; } = false;

    /// <summary>
    /// When <see cref="MethodEncryption"/> is enabled and native <c>win-x64</c> packing is active,
    /// leaves method IL encrypted in the loaded PE image and decrypts each method body on demand
    /// inside a native <c>ICorJitCompiler::compileMethod</c> hook in <c>Obfy.NativeHost</c>, wiping
    /// the temporary plaintext buffer immediately after compilation. Falls back to managed
    /// <see cref="MethodEncryption"/> on libraries or portable/unpacked runs.
    /// </summary>
    public bool JitHookMethodEncryption { get; set; } = false;

    /// <summary>
    /// Whether to apply post-write PE and CLI metadata anti-analysis hardening (scrubs DOS stub text
    /// and COFF/linker build timestamps, randomizes PE section names, and injects a benign
    /// non-standard CLI metadata stream). Available on <see cref="RuntimeProfile.Default"/> only.
    /// </summary>
    public bool AntiMetadataAnalysis { get; set; } = false;

    /// <summary>
    /// Opt-in experimental pre-JIT native offloading for eligible pure static primitive leaf methods.
    /// Compiles each eligible method ahead of time to position-independent Win64 and/or SysV AMD64
    /// machine code, stores the blob encrypted in a <c>HasFieldRVA</c> buffer, maps the host-ABI blob
    /// into strict <c>W^X</c> memory (<c>RW</c> then <c>RX</c>) at runtime, and replaces the IL body
    /// with an unmanaged <c>calli</c> stub. Available on <see cref="RuntimeProfile.Default"/> (x64) only.
    /// </summary>
    public bool NativeOffload { get; set; } = false;

    /// <summary>
    /// Target ABI(s) emitted when <see cref="NativeOffload"/> is enabled: <see cref="NativeOffloadAbi.All"/>
    /// (both Win64 and SysV AMD64), <see cref="NativeOffloadAbi.Win64"/> (Windows x64 only), or
    /// <see cref="NativeOffloadAbi.SysVAmd64"/> (Linux/macOS x64 only). Single-ABI targeting halves
    /// embedded native payload size and removes unused platform P/Invokes and code blobs.
    /// </summary>
    public NativeOffloadAbi NativeOffloadAbi { get; set; } = NativeOffloadAbi.All;

    /// <summary>
    /// Controls whether <see cref="NativeOffload"/> compiles all eligible leaf methods or only
    /// types/methods decorated with <c>[ObfyNativeOffload]</c> / <c>[ObfyInclude(ObfyFeature.NativeOffload)]</c>
    /// (or matching an <c>inclusions.rules</c> selector).
    /// </summary>
    public ProtectionTargetMode NativeOffloadTargetMode { get; set; } = ProtectionTargetMode.All;

    /// <summary>
    /// Controls whether <see cref="MethodEncryption"/> encrypts all eligible methods or only
    /// types/methods decorated with <c>[ObfyEncryptMethod]</c> / <c>[ObfyInclude(ObfyFeature.MethodEncryption)]</c>
    /// (or matching an <c>inclusions.rules</c> selector).
    /// </summary>
    public ProtectionTargetMode MethodEncryptionTargetMode { get; set; } = ProtectionTargetMode.All;

    /// <summary>
    /// Application-aware RASP check callback and opt-in shelf-life/expiration settings.
    /// </summary>
    public RaspSettings Rasp { get; set; } = new();

    public ProtectionSettings Clone() => new()
    {
        AntiDebug = AntiDebug,
        AntiDebugStealth = AntiDebugStealth,
        AntiTamper = AntiTamper?.Clone()!,
        AntiDecompiler = AntiDecompiler?.Clone()!,
        AntiDump = AntiDump,
        ReferenceProxy = ReferenceProxy,
        ProxyExternalCalls = ProxyExternalCalls,
        MethodEncryption = MethodEncryption,
        LazyMethodEncryption = LazyMethodEncryption,
        JitHookMethodEncryption = JitHookMethodEncryption,
        AntiMetadataAnalysis = AntiMetadataAnalysis,
        NativeOffload = NativeOffload,
        NativeOffloadAbi = NativeOffloadAbi,
        NativeOffloadTargetMode = NativeOffloadTargetMode,
        MethodEncryptionTargetMode = MethodEncryptionTargetMode,
        Rasp = Rasp?.Clone()!
    };
}

/// <summary>
/// Application-aware RASP check callback and opt-in shelf-life/expiration settings.
/// </summary>
public class RaspSettings
{
    /// <summary>
    /// Optional static callback method name (<c>Namespace.Type.Method</c> or <c>Type.Method</c>) invoked
    /// when <see cref="ProtectionSettings.AntiDebug"/> detects a debugger, profiler, or startup hook.
    /// Overrides <c>[ObfyRaspCallback(ObfyRaspEvent.Debug)]</c> when specified.
    /// </summary>
    public string? DebugCallback { get; set; }

    /// <summary>
    /// Optional static callback method name invoked when <see cref="AntiTamperSettings.Enabled"/> detects
    /// on-disk PE tampering, forwarded host digest mismatch, or in-memory IL modification.
    /// Overrides <c>[ObfyRaspCallback(ObfyRaspEvent.Tamper)]</c> when specified.
    /// </summary>
    public string? TamperCallback { get; set; }

    /// <summary>
    /// Optional static callback method name invoked when <see cref="ExpirationDateUtc"/> has passed
    /// (or a clock rollback is detected). Overrides <c>[ObfyRaspCallback(ObfyRaspEvent.Expiration)]</c>.
    /// </summary>
    public string? ExpirationCallback { get; set; }

    /// <summary>
    /// Optional static callback method name (<c>void()</c> or <c>void(int daysRemaining)</c>) invoked once
    /// when the current UTC time enters the <see cref="ExpirationWarningDays"/> window before
    /// <see cref="ExpirationDateUtc"/>.
    /// </summary>
    public string? ExpirationWarningCallback { get; set; }

    /// <summary>
    /// When <see langword="true"/> and a <c>void</c> RASP callback is invoked, suppresses Obfy's default
    /// termination/exception after the callback returns so the application can handle the event itself.
    /// Callbacks returning <see cref="bool"/> always control suppression per invocation
    /// (<see langword="true"/> = handled/suppress default action; <see langword="false"/> = proceed with default action).
    /// </summary>
    public bool SuppressDefaultAction { get; set; } = false;

    /// <summary>
    /// Optional ISO-8601 UTC expiration date or timestamp (e.g. <c>2027-01-31</c> or
    /// <c>2027-01-31T23:59:59Z</c>). When set, injects opt-in shelf-life expiration checks across all
    /// runtime profiles (Default, NativeAOT, Unity IL2CPP, Blazor WASM).
    /// </summary>
    public string? ExpirationDateUtc { get; set; }

    /// <summary>
    /// Optional number of days (0–365) before <see cref="ExpirationDateUtc"/> during which
    /// <see cref="ExpirationWarningCallback"/> (or <c>[ObfyRaspCallback(ObfyRaspEvent.ExpirationWarning)]</c>)
    /// is invoked without blocking execution.
    /// </summary>
    [Range(0, 365)]
    public int ExpirationWarningDays { get; set; } = 0;

    /// <summary>
    /// Whether to inject the shelf-life check at the assembly entry point when <see cref="ExpirationDateUtc"/> is set.
    /// </summary>
    public bool CheckExpirationAtEntryPoint { get; set; } = true;

    /// <summary>
    /// Whether to inject the shelf-life check at the module initializer (<c>.cctor</c>) when
    /// <see cref="ExpirationDateUtc"/> is set.
    /// </summary>
    public bool CheckExpirationAtModuleInitializer { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default) and <see cref="ExpirationDateUtc"/> is set, also rejects
    /// system clocks rolled back more than 24 hours before the build UTC timestamp.
    /// </summary>
    public bool CheckClockRollback { get; set; } = true;

    /// <summary>
    /// Parses <paramref name="value"/> as a UTC <see cref="DateTime"/>. Date-only strings (<c>YYYY-MM-DD</c>)
    /// expire at the end of that UTC day (<c>23:59:59.9999999Z</c> / start of the following UTC day).
    /// </summary>
    public static bool TryParseExpirationDateUtc(string? value, out DateTime utcDateTime)
    {
        utcDateTime = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dateOnly))
        {
            utcDateTime = dateOnly.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            return true;
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            utcDateTime = dto.UtcDateTime;
            return true;
        }

        return false;
    }

    /// <summary>
    /// When <see langword="true"/> alongside <see cref="ProtectionSettings.AntiDebug"/>, injects
    /// managed Android/iOS Mobile RASP checks (root/jailbreak path indicators and <c>/proc/self/maps</c>
    /// Frida/Magisk/Xposed/Substrate hooking detection) into the runtime anti-debug gate.
    /// Zero P/Invoke; compatible with .NET MAUI Android/iOS, Unity IL2CPP, and NativeAOT.
    /// </summary>
    public bool EnableMobileRasp { get; set; } = false;

    public RaspSettings Clone() => new()
    {
        DebugCallback = DebugCallback,
        TamperCallback = TamperCallback,
        ExpirationCallback = ExpirationCallback,
        ExpirationWarningCallback = ExpirationWarningCallback,
        SuppressDefaultAction = SuppressDefaultAction,
        ExpirationDateUtc = ExpirationDateUtc,
        ExpirationWarningDays = ExpirationWarningDays,
        CheckExpirationAtEntryPoint = CheckExpirationAtEntryPoint,
        CheckExpirationAtModuleInitializer = CheckExpirationAtModuleInitializer,
        CheckClockRollback = CheckClockRollback,
        EnableMobileRasp = EnableMobileRasp
    };
}

/// <summary>
/// Opt-in offline asymmetric RSA-3072 software licensing enforcement settings.
/// Injects a zero-dependency license gate into the protected assembly (bound to Anti-Tamper and hardened
/// by Control Flow / Symbol Renaming / String Encryption) and enforces <c>[ObfyRequireLicense]</c> gates.
/// </summary>
public class LicensingSettings
{
    /// <summary>Enable offline license enforcement pass.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Inline SPKI RSA public key PEM (<c>-----BEGIN PUBLIC KEY-----</c>).</summary>
    public string? PublicKeyPem { get; set; }

    /// <summary>Path to an SPKI RSA public key PEM file (used when <see cref="PublicKeyPem"/> is unset).</summary>
    public string? PublicKeyFile { get; set; }

    /// <summary>Expected <c>product</c> claim inside the signed <c>.obfylic</c> file.</summary>
    public string? ProductName { get; set; }

    /// <summary>Default license filename searched beside the entry assembly or current directory.</summary>
    public string LicenseFileName { get; set; } = "license.obfylic";

    /// <summary>Whether to inject a base license check at the assembly entry point.</summary>
    public bool CheckAtEntryPoint { get; set; } = true;

    /// <summary>Whether to inject a base license check at the module initializer (<c>.cctor</c>).</summary>
    public bool CheckAtModuleInitializer { get; set; } = false;

    /// <summary>When <see langword="true"/>, requires every license to carry a matching machine HWID claim.</summary>
    public bool EnforceHardwareId { get; set; } = false;

    /// <summary>Optional product salt mixed into machine HWID computation (defaults to <see cref="ProductName"/>).</summary>
    public string? HardwareSalt { get; set; }

    /// <summary>Optional application major version checked against the license's <c>maxMajorVersion</c> claim (0 disables the check).</summary>
    [Range(0, 9999)]
    public int CurrentMajorVersion { get; set; } = 0;

    /// <summary>Clock-skew tolerance in minutes for <c>issuedUtc</c>/<c>expiresUtc</c> checks (0–1440, default 5).</summary>
    [Range(0, 1440)]
    public int AllowClockSkewMinutes { get; set; } = 5;

    /// <summary>Optional RASP callback (<c>Namespace.Type.Method</c>) invoked when license validation fails.</summary>
    public string? InvalidCallback { get; set; }

    /// <summary>When <see langword="true"/>, suppresses the default exception after invoking <see cref="InvalidCallback"/>.</summary>
    public bool SuppressDefaultAction { get; set; } = false;

    public LicensingSettings Clone() => new()
    {
        Enabled = Enabled,
        PublicKeyPem = PublicKeyPem,
        PublicKeyFile = PublicKeyFile,
        ProductName = ProductName,
        LicenseFileName = LicenseFileName,
        CheckAtEntryPoint = CheckAtEntryPoint,
        CheckAtModuleInitializer = CheckAtModuleInitializer,
        EnforceHardwareId = EnforceHardwareId,
        HardwareSalt = HardwareSalt,
        CurrentMajorVersion = CurrentMajorVersion,
        AllowClockSkewMinutes = AllowClockSkewMinutes,
        InvalidCallback = InvalidCallback,
        SuppressDefaultAction = SuppressDefaultAction
    };
}

/// <summary>
/// Target native ABI selection for <see cref="ProtectionSettings.NativeOffload"/>.
/// </summary>
public enum NativeOffloadAbi
{
    /// <summary>
    /// Emit Win64, SysV AMD64, and ARM64 native blobs (portable across Windows, Linux, and macOS x64/ARM64).
    /// </summary>
    [System.ComponentModel.Description("All (Win64 + SysV + ARM64)")]
    All,

    /// <summary>
    /// Emit only the Win64 native blob (Windows x64 only; omits SysV/ARM64 code and libc P/Invokes).
    /// </summary>
    [System.ComponentModel.Description("Win64 only")]
    Win64,

    /// <summary>
    /// Emit only the SysV AMD64 native blob (Linux/macOS x64 only; omits Win64/ARM64 code and kernel32 P/Invokes).
    /// </summary>
    [System.ComponentModel.Description("SysV AMD64 only")]
    SysVAmd64,

    /// <summary>
    /// Emit only the ARM64 (AAPCS64) native blob (Windows, Linux, and macOS ARM64; omits x64 blobs).
    /// </summary>
    [System.ComponentModel.Description("ARM64 only")]
    Arm64
}

/// <summary>
/// Settings for anti-tamper detection. Gated off for NativeAOT / Unity IL2CPP / Blazor WASM
/// because runtime integrity checking cannot hash an IL DLL on disk on those runtimes.
/// </summary>
public class AntiTamperSettings
{
    /// <summary>
    /// Whether anti-tamper detection is enabled.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Whether to check integrity at the entry point method.
    /// </summary>
    public bool CheckEntryPoint { get; set; } = true;

    /// <summary>
    /// Whether to check integrity at the module initializer (.cctor).
    /// </summary>
    public bool CheckModuleInitializer { get; set; } = true;

    /// <summary>
    /// Whether to verify runtime in-memory IL hashes in addition to on-disk PE integrity.
    /// </summary>
    public bool VerifyInMemoryIl { get; set; } = false;

    public AntiTamperSettings Clone() => new()
    {
        Enabled = Enabled,
        CheckEntryPoint = CheckEntryPoint,
        CheckModuleInitializer = CheckModuleInitializer,
        VerifyInMemoryIl = VerifyInMemoryIl
    };
}

/// <summary>
/// Settings for anti-decompiler protection.
/// </summary>
public class AntiDecompilerSettings
{
    /// <summary>
    /// Whether anti-decompiler protection is enabled.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Whether to inject junk types and methods to clutter analysis.
    /// </summary>
    public bool InjectJunkTypes { get; set; } = true;

    /// <summary>
    /// Whether to add the SuppressIldasm attribute. Current disassemblers ignore it.
    /// </summary>
    public bool AddSuppressIldasmAttribute { get; set; } = true;

    /// <summary>
    /// Inject internal <c>ConfusedByAttribute</c> / <c>DotfuscatorAttribute</c> types and assembly
    /// attributes. Names are pinned against renaming so name-based detectors can see them.
    /// This does not block de4dot.
    /// </summary>
    public bool AddDecoyAttributes { get; set; } = true;

    /// <summary>
    /// Number of junk types to inject.
    /// </summary>
    [Range(1, 50)]
    public int JunkTypeCount { get; set; } = 5;

    /// <summary>
    /// Number of junk methods per type.
    /// </summary>
    [Range(1, 20)]
    public int JunkMethodsPerType { get; set; } = 3;

    /// <summary>
    /// When <see langword="true"/>, diversifies live-method anti-decompiler traps across 5
    /// mathematically equivalent MBA/modular opaque-predicate families and randomized switch
    /// topologies per method (seeded via <c>ObfyRandom</c>) to defeat signature-based deobfuscators.
    /// </summary>
    public bool PolymorphicConfusion { get; set; } = true;

    public AntiDecompilerSettings Clone() => new()
    {
        Enabled = Enabled,
        InjectJunkTypes = InjectJunkTypes,
        AddSuppressIldasmAttribute = AddSuppressIldasmAttribute,
        AddDecoyAttributes = AddDecoyAttributes,
        JunkTypeCount = JunkTypeCount,
        JunkMethodsPerType = JunkMethodsPerType,
        PolymorphicConfusion = PolymorphicConfusion
    };
}

/// <summary>
/// Settings for metadata removal.
/// </summary>
public class MetadataSettings
{
    /// <summary>
    /// Whether to remove debug information (PDB references).
    /// </summary>
    public bool RemoveDebugInfo { get; set; } = true;

    /// <summary>
    /// Whether to remove custom attributes.
    /// </summary>
    public bool RemoveAttributes { get; set; } = true;

    /// <summary>
    /// Whether to strip XML documentation.
    /// </summary>
    public bool StripDocumentation { get; set; } = true;

    /// <summary>
    /// Whether to strip assembly-level informational metadata attributes (company, product,
    /// configuration, informational version, description, copyright, trademark, metadata).
    /// </summary>
    public bool StripAssemblyMetadata { get; set; } = false;

    /// <summary>
    /// Whether to clear <c>ParamDef.Name</c> metadata on non-public and non-virtual methods.
    /// </summary>
    public bool StripParameterNames { get; set; } = false;

    /// <summary>
    /// Whether to conservatively prune unreachable internal/private types and methods.
    /// </summary>
    public bool PruneUnusedMetadata { get; set; } = false;

    /// <summary>
    /// Whether to strip compiler-generated <c>NullableAttribute</c> and
    /// <c>NullableContextAttribute</c> annotations.
    /// </summary>
    public bool StripNullabilityAttributes { get; set; } = false;

    /// <summary>
    /// Whether to emit a remapped private Portable PDB matching the obfuscated assembly's final
    /// tokens and IL offsets when a sibling input <c>.pdb</c> is present. Keeps only a filename-only
    /// CodeView entry (never local machine paths) in the public PE for private symbol-server matching.
    /// </summary>
    public bool EmitPrivatePdb { get; set; } = false;

    /// <summary>
    /// Optional separate directory where remapped private Portable PDBs are written as
    /// <c>&lt;AssemblyName&gt;.pdb</c>. When null or whitespace, private PDBs are written next to the
    /// output assembly as <c>&lt;AssemblyName&gt;.private.pdb</c> so the CLR does not load them automatically.
    /// </summary>
    public string? PrivatePdbDirectory { get; set; }

    /// <summary>
    /// Whether to strip <c>Obfy.Attributes.*</c> custom attributes and unreferenced <c>Obfy.Attributes</c>
    /// assembly references after obfuscation so protected binaries carry zero Obfy markers and do not need
    /// <c>Obfy.Attributes.dll</c> at runtime. Defaults to <see langword="true"/>.
    /// </summary>
    public bool StripObfyAttributes { get; set; } = true;

    public MetadataSettings Clone() => new()
    {
        RemoveDebugInfo = RemoveDebugInfo,
        RemoveAttributes = RemoveAttributes,
        StripDocumentation = StripDocumentation,
        StripAssemblyMetadata = StripAssemblyMetadata,
        StripParameterNames = StripParameterNames,
        PruneUnusedMetadata = PruneUnusedMetadata,
        StripNullabilityAttributes = StripNullabilityAttributes,
        EmitPrivatePdb = EmitPrivatePdb,
        PrivatePdbDirectory = PrivatePdbDirectory,
        StripObfyAttributes = StripObfyAttributes
    };
}

/// <summary>
/// Rules for excluding types, methods, or namespaces from obfuscation.
/// </summary>
public class ExclusionRules
{
    /// <summary>
    /// Namespace patterns to exclude (supports wildcards).
    /// </summary>
    public List<string> Namespaces { get; set; } = new();

    /// <summary>
    /// Type name patterns to exclude (supports wildcards).
    /// </summary>
    public List<string> Types { get; set; } = new();

    /// <summary>
    /// Method name patterns to exclude (supports wildcards).
    /// </summary>
    public List<string> Methods { get; set; } = new();

    /// <summary>
    /// Attribute types that mark members for exclusion.
    /// </summary>
    public List<string> Attributes { get; set; } = new()
    {
        "SerializableAttribute",
        "DataContractAttribute",
        "DataMemberAttribute",
        "JsonPropertyNameAttribute",
        "JsonPropertyAttribute",
        "XmlElementAttribute",
        "XmlAttributeAttribute"
    };

    /// <summary>
    /// Metadata-aware exclusion selector rules matching by attribute, base type, interface, visibility,
    /// return type, or name patterns, optionally scoped to specific features.
    /// </summary>
    public List<MemberSelectorRule> Rules { get; set; } = new();

    public ExclusionRules Clone() => new()
    {
        Namespaces = ObfySettings.CloneList(Namespaces),
        Types = ObfySettings.CloneList(Types),
        Methods = ObfySettings.CloneList(Methods),
        Attributes = ObfySettings.CloneList(Attributes),
        Rules = Rules is null ? null! : Rules.Select(static r => r.Clone()).ToList()
    };
}

/// <summary>
/// Optional allow-list. Empty lists mean no allow-list (everything is a candidate).
/// Patterns use the same wildcards as exclusions and match short names. Dimensions are OR'd:
/// a type matches if its namespace, type name, or (for methods) method name hits a pattern.
/// </summary>
public class InclusionRules
{
    public List<string> Namespaces { get; set; } = new();

    public List<string> Types { get; set; } = new();

    public List<string> Methods { get; set; } = new();

    /// <summary>
    /// Metadata-aware inclusion selector rules matching by attribute, base type, interface, visibility,
    /// return type, or name patterns, optionally scoped to specific features.
    /// </summary>
    public List<MemberSelectorRule> Rules { get; set; } = new();

    [JsonIgnore]
    public bool HasAny =>
        (Namespaces?.Count ?? 0) > 0 ||
        (Types?.Count ?? 0) > 0 ||
        (Methods?.Count ?? 0) > 0 ||
        (Rules?.Any(static r => r is not null && r.HasAnyPredicate) ?? false);

    public InclusionRules Clone() => new()
    {
        Namespaces = ObfySettings.CloneList(Namespaces),
        Types = ObfySettings.CloneList(Types),
        Methods = ObfySettings.CloneList(Methods),
        Rules = Rules is null ? null! : Rules.Select(static r => r.Clone()).ToList()
    };
}

/// <summary>
/// Runtime the obfuscated assembly will run on. NativeAOT, Unity IL2CPP, and Blazor WASM disable
/// <c>unmanagedStrings</c>, <c>methodEncryption</c> (including <c>lazyMethodEncryption</c>),
/// <c>jitHookMethodEncryption</c>, <c>antiDump</c>, <c>antiMetadataAnalysis</c>,
/// <c>nativeOffload</c>, <c>antiTamper</c>, <c>dependencyEmbedding</c>, and <c>packing</c>
/// (including <c>selfContained</c>); <c>antiDebug</c> (and <c>antiDebugStealth</c> when enabled)
/// stays on without kernel32 P/Invoke, and <c>virtualization</c> stays enabled via reflection-free
/// static IL dispatch. Unity IL2CPP and Blazor WASM also disable <c>rewriteXaml</c> (NativeAOT
/// warns that <c>.xbf</c> is not rewritten).
/// </summary>
public enum RuntimeProfile
{
    [System.ComponentModel.Description("Default")]
    Default,

    [System.ComponentModel.Description("NativeAOT")]
    NativeAot,

    [System.ComponentModel.Description("Unity IL2CPP")]
    UnityIl2Cpp,

    [System.ComponentModel.Description("Blazor WebAssembly")]
    BlazorWasm
}

/// <summary>
/// Re-sign the output assembly with a strong-name key.
/// </summary>
public class SigningSettings
{
    public bool Enabled { get; set; }

    /// <summary>Path to an .snk, .pfx, or .p12 file.</summary>
    public string? KeyFile { get; set; }

    /// <summary>
    /// Name of the environment variable that holds the PFX password. Required for .pfx/.p12;
    /// unused for .snk. Empty PFX passwords are not supported.
    /// </summary>
    public string? PasswordEnvironmentVariable { get; set; }

    public SigningSettings Clone() => new()
    {
        Enabled = Enabled,
        KeyFile = KeyFile,
        PasswordEnvironmentVariable = PasswordEnvironmentVariable
    };
}

/// <summary>
/// Embed sibling <c>{name}.dll</c> files (matching assembly refs next to the input) as resources
/// loaded via AppDomain.AssemblyResolve. Disabled on NativeAot / UnityIl2Cpp / BlazorWasm.
/// </summary>
public class DependencyEmbeddingSettings
{
    public bool Enabled { get; set; }

    public List<string> IncludePatterns { get; set; } = new() { "*.dll" };

    public List<string> ExcludePatterns { get; set; } = new() { "*.resources.dll" };

    public DependencyEmbeddingSettings Clone() => new()
    {
        Enabled = Enabled,
        IncludePatterns = ObfySettings.CloneList(IncludePatterns),
        ExcludePatterns = ObfySettings.CloneList(ExcludePatterns)
    };
}

/// <summary>
/// Embed a customer or build identifier as an assembly custom-attribute constructor argument
/// and a public <c>Id</c> field. The type name <c>WatermarkAttribute</c> is pinned against
/// renaming. Plaintext metadata, not confidentiality — do not put secrets in <see cref="Id"/>.
/// </summary>
public class WatermarkSettings : IValidatableObject
{
    public bool Enabled { get; set; }

    /// <summary>Plaintext identifier written into the custom assembly attribute or encrypted inside the steganographic RVA blob. Required when <see cref="Enabled"/> is true.</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// When true, omit the plaintext <c>WatermarkAttribute</c> and embed an HMAC-SHA256-authenticated,
    /// salted-XOR-encrypted payload inside an opaque <c>HasFieldRVA</c> static field instead.
    /// </summary>
    public bool Steganographic { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(Id?.Trim()))
        {
            yield return new ValidationResult(
                "Watermark is enabled but no id was specified.",
                new[] { nameof(Id) });
        }
    }

    public WatermarkSettings Clone() => new()
    {
        Enabled = Enabled,
        Id = Id,
        Steganographic = Steganographic
    };
}

/// <summary>
/// Reuse a previous output when the input bytes and settings have not changed.
/// </summary>
public class IncrementalSettings
{
    public bool Enabled { get; set; }

    public IncrementalSettings Clone() => new()
    {
        Enabled = Enabled
    };
}

/// <summary>
/// Tier-3 polymorphic IL virtualization across all runtime profiles via reflection-free static
/// IL dispatch (supports <c>catch</c>/<c>finally</c>/<c>fault</c> EH, closed generics, custom
/// structs, <c>byref</c>/<c>ref</c>/<c>out</c>, and <c>switch</c>; skips <c>filter</c> EH, open
/// generics, <c>Nullable{T}</c>, <c>IntPtr</c>/<c>UIntPtr</c>, <c>ref struct</c>, <c>byref</c>
/// returns, and constructors). Per-build opcode permutation and encrypted pools. Off in every
/// preset. Deterrent, not confidentiality.
/// </summary>
public class VirtualizationSettings
{
    public bool Enabled { get; set; }

    [Range(1, 256)]
    public int MaxMethods { get; set; } = 32;

    /// <summary>
    /// Number of independent polymorphic VM interpreter instances to emit into the assembly
    /// (1–4). When greater than 1 (managed VM mode), virtualized methods are partitioned across
    /// distinct VM types, each with its own HMAC-derived opcode permutation, switch topology,
    /// cloned handler set, XOR keystream, and encrypted string/constant pools.
    /// </summary>
    [Range(1, 4)]
    public int VmInstances { get; set; } = 1;

    /// <summary>
    /// When <see langword="true"/> together with native packing (<see cref="PackingSettings.Enabled"/>
    /// with a native RID), moves the VM bytecode decryption, rolling keystream, opcode dispatch,
    /// stack arithmetic/branching, and EH state machine into the C11 <c>vm_core</c> interpreter
    /// inside <c>Obfy.NativeHost</c>, stripping the managed interpreter loop and bytecode from the PE.
    /// </summary>
    public bool NativeVm { get; set; }

    /// <summary>
    /// Controls whether virtualization selects all eligible methods or only types/methods decorated with
    /// <c>[ObfyVirtualize]</c> / <c>[ObfyInclude(ObfyFeature.Virtualization)]</c> (or matching an
    /// <c>inclusions.rules</c> selector).
    /// </summary>
    public ProtectionTargetMode TargetMode { get; set; } = ProtectionTargetMode.All;

    public VirtualizationSettings Clone() => new()
    {
        Enabled = Enabled,
        MaxMethods = MaxMethods,
        VmInstances = VmInstances,
        NativeVm = NativeVm,
        TargetMode = TargetMode
    };
}

/// <summary>
/// After save, emit a native CLR-host stub (<c>win-x64</c>, <c>win-arm64</c>, <c>linux-x64</c>,
/// or <c>osx-arm64</c>) that replaces the managed PE (framework-dependent by default, or
/// self-contained via adjacent <c>dotnet_root</c> layout), or a portable sibling managed launcher.
/// Not Pre-JIT.
/// Requires an entry point; a missing entry point fails the run after the obfuscated file has
/// already been written.
/// </summary>
public class PackingSettings
{
    public static readonly string[] SupportedRids = ["win-x64", "win-arm64", "linux-x64", "osx-arm64", "portable"];

    /// <summary>
    /// When true, pack after save. Default <see cref="Rid"/> is <c>win-x64</c> (native host
    /// replacing the PE). Off in every preset.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Target RID: <c>win-x64</c> (default native host), <c>win-arm64</c>, <c>linux-x64</c>,
    /// <c>osx-arm64</c>, or <c>portable</c> (managed <c>{name}.launcher.exe</c>). Empty/null is
    /// <c>win-x64</c>; any other value fails validation.
    /// </summary>
    public string Rid { get; set; } = "win-x64";

    /// <summary>
    /// Optional path to a custom or pre-built native host binary. When omitted, Obfy falls back to
    /// <c>OBFY_NATIVE_HOST_PATH</c> and then the embedded host resource for <see cref="Rid"/>.
    /// </summary>
    public string? HostPath { get; set; }

    /// <summary>
    /// When <see langword="true"/>, emit a self-contained native host that resolves a bundled
    /// .NET runtime strictly from app-local locations (<c>exe_dir</c>, <c>exe_dir/runtime</c>,
    /// <c>exe_dir/runtime/host/fxr</c>, or <c>exe_dir/host/fxr</c>) and fails closed instead of
    /// falling back to a machine-wide runtime. Requires a native <see cref="Rid"/>.
    /// </summary>
    public bool SelfContained { get; set; } = false;

    /// <summary>
    /// When <see langword="true"/> together with <see cref="SelfContained"/>, embeds the compressed
    /// self-contained .NET runtime archive directly inside the native executable (authenticated by
    /// SHA-256 inside the AES-256-GCM overlay) and extracts it once on first launch into a
    /// content-addressed local cache instead of staging an adjacent <c>runtime/</c> directory.
    /// </summary>
    public bool SingleFileBundle { get; set; } = false;

    /// <summary>
    /// When <see langword="true"/> together with native packing, replaces the fixed XOR overlay key
    /// reconstruction with a per-build randomized 64-byte ARX/S-box key-schedule bytecode program
    /// authenticated in the AES-256-GCM AAD (<c>OBFY_FLAG_POLY_KDF</c>). Automatically enabled
    /// when <see cref="VirtualizationSettings.NativeVm"/> is active.
    /// </summary>
    public bool PolymorphicKeySchedule { get; set; } = false;

    /// <summary>
    /// Optional path to a self-contained runtime directory (flat publish output or standard
    /// <c>dotnet_root</c> layout with <c>host/fxr</c> and <c>shared</c>). When omitted, Obfy
    /// probes the input assembly's directory and its <c>runtime</c> subdirectory.
    /// </summary>
    public string? RuntimeRoot { get; set; }

    [JsonIgnore]
    public bool IsNativeWin64 =>
        string.IsNullOrWhiteSpace(Rid) ||
        Rid.Equals("win-x64", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsNativeWinArm64 =>
        Rid != null && Rid.Equals("win-arm64", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsNativeLinux64 =>
        Rid != null && Rid.Equals("linux-x64", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsNativeMacOsArm64 =>
        Rid != null && Rid.Equals("osx-arm64", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsWindowsNative => IsNativeWin64 || IsNativeWinArm64;

    [JsonIgnore]
    public bool IsPosixNative => IsNativeLinux64 || IsNativeMacOsArm64;

    [JsonIgnore]
    public bool IsNative => IsWindowsNative || IsPosixNative;

    [JsonIgnore]
    public bool IsPortable =>
        Rid != null && Rid.Equals("portable", StringComparison.OrdinalIgnoreCase);

    public PackingSettings Clone() => new()
    {
        Enabled = Enabled,
        Rid = Rid,
        HostPath = HostPath,
        SelfContained = SelfContained,
        SingleFileBundle = SingleFileBundle,
        PolymorphicKeySchedule = PolymorphicKeySchedule,
        RuntimeRoot = RuntimeRoot
    };
}

/// <summary>
/// Settings for resource encryption.
/// </summary>
public class ResourceEncryptionSettings
{
    /// <summary>
    /// Whether resource encryption is enabled.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// The encryption algorithm to use.
    /// </summary>
    public EncryptionAlgorithm Algorithm { get; set; } = EncryptionAlgorithm.Aes256;

    /// <summary>
    /// Patterns for resources to include (supports wildcards: *, ?).
    /// Default includes all resources.
    /// </summary>
    public List<string> IncludePatterns { get; set; } = new() { "*" };

    /// <summary>
    /// Patterns for resources to exclude (supports wildcards: *, ?).
    /// Excluded patterns take precedence over include patterns.
    /// *.resources is excluded by default so ResourceManager satellite files keep working.
    /// Obfy.Embedded.* is excluded so packed dependency DLLs stay plaintext for Assembly.Load;
    /// resource encryption also hard-skips that prefix even if this list is overwritten.
    /// </summary>
    public List<string> ExcludePatterns { get; set; } = new() { "*.resources", "Obfy.Embedded.*" };

    public ResourceEncryptionSettings Clone() => new()
    {
        Enabled = Enabled,
        Algorithm = Algorithm,
        IncludePatterns = ObfySettings.CloneList(IncludePatterns),
        ExcludePatterns = ObfySettings.CloneList(ExcludePatterns)
    };
}

/// <summary>
/// Settings for constant (numeric) encryption obfuscation.
/// </summary>
public class ConstantEncryptionSettings
{
    /// <summary>
    /// Whether constant encryption is enabled.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// The encryption algorithm to use.
    /// </summary>
    public EncryptionAlgorithm Algorithm { get; set; } = EncryptionAlgorithm.Xor;

    /// <summary>
    /// Whether to encrypt integer (int) constants.
    /// </summary>
    public bool EncryptIntegers { get; set; } = true;

    /// <summary>
    /// Whether to encrypt long constants.
    /// </summary>
    public bool EncryptLongs { get; set; } = true;

    /// <summary>
    /// Whether to encrypt float constants.
    /// </summary>
    public bool EncryptFloats { get; set; } = true;

    /// <summary>
    /// Whether to encrypt double constants.
    /// </summary>
    public bool EncryptDoubles { get; set; } = true;

    /// <summary>
    /// Minimum absolute value for integer encryption.
    /// Values with |value| less than this threshold are skipped.
    /// Default: 2 (skips -1, 0, 1)
    /// </summary>
    [Range(0, 1000)]
    public int IntegerThreshold { get; set; } = 2;

    /// <summary>
    /// Minimum absolute value for long encryption.
    /// </summary>
    [Range(0, 1000)]
    public long LongThreshold { get; set; } = 2;

    /// <summary>
    /// Skip common float values (0.0f, 1.0f, -1.0f).
    /// </summary>
    public bool SkipCommonFloats { get; set; } = true;

    /// <summary>
    /// Skip common double values (0.0, 1.0, -1.0).
    /// </summary>
    public bool SkipCommonDoubles { get; set; } = true;

    /// <summary>
    /// Whether to rewrite eligible 32-bit integer arithmetic operations and selected constants
    /// using verifiable Mixed Boolean-Arithmetic (MBA) expressions.
    /// </summary>
    public bool EnableMbaExpressions { get; set; } = false;

    public ConstantEncryptionSettings Clone() => new()
    {
        Enabled = Enabled,
        Algorithm = Algorithm,
        EncryptIntegers = EncryptIntegers,
        EncryptLongs = EncryptLongs,
        EncryptFloats = EncryptFloats,
        EncryptDoubles = EncryptDoubles,
        IntegerThreshold = IntegerThreshold,
        LongThreshold = LongThreshold,
        SkipCommonFloats = SkipCommonFloats,
        SkipCommonDoubles = SkipCommonDoubles,
        EnableMbaExpressions = EnableMbaExpressions
    };
}

/// <summary>
/// Settings for assembly merging.
/// </summary>
public class AssemblyMergeSettings
{
    /// <summary>
    /// Whether assembly merging is enabled.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Make merged types internal (recommended for obfuscation).
    /// When true, public types from secondary assemblies become internal.
    /// </summary>
    public bool Internalize { get; set; } = true;

    /// <summary>
    /// Preserve debug information in merged assembly.
    /// </summary>
    public bool PreserveDebugInfo { get; set; } = false;

    /// <summary>
    /// Additional directories to search for resolving dependencies.
    /// </summary>
    public List<string> SearchDirectories { get; set; } = new();

    /// <summary>
    /// Assembly patterns to exclude from merging (keep as references).
    /// Supports wildcards: System.*, Microsoft.*
    /// </summary>
    public List<string> ExcludePatterns { get; set; } = new();

    public AssemblyMergeSettings Clone() => new()
    {
        Enabled = Enabled,
        Internalize = Internalize,
        PreserveDebugInfo = PreserveDebugInfo,
        SearchDirectories = ObfySettings.CloneList(SearchDirectories),
        ExcludePatterns = ObfySettings.CloneList(ExcludePatterns)
    };
}
