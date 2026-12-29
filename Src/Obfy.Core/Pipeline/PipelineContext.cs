using dnlib.DotNet;
using Microsoft.CodeAnalysis.CSharp;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Utilities;

namespace Obfy.Core.Pipeline;

/// <summary>
/// Shared context passed through the obfuscation pipeline.
/// Contains the module/syntax tree being processed and accumulated results.
/// </summary>
public class PipelineContext
{
    /// <summary>
    /// Gets the type of target being processed.
    /// </summary>
    public TargetType TargetType { get; init; }

    /// <summary>
    /// Gets or sets the dnlib ModuleDef for assembly targets.
    /// </summary>
    public ModuleDef? Module { get; set; }

    /// <summary>
    /// Gets or sets the Roslyn compilation for source code targets.
    /// </summary>
    public CSharpCompilation? Compilation { get; set; }

    /// <summary>
    /// Returns the assembly module, throwing if this is not an assembly context. Assembly obfuscators
    /// call this instead of dereferencing <see cref="Module"/> with <c>!</c>.
    /// </summary>
    public ModuleDef RequireModule() =>
        Module ?? throw new InvalidOperationException(
            $"No assembly module is available (target type is {TargetType}).");

    /// <summary>
    /// Returns the Roslyn compilation, throwing if this is not a source-code context. Source
    /// obfuscators call this instead of dereferencing <see cref="Compilation"/> with <c>!</c>.
    /// </summary>
    public CSharpCompilation RequireCompilation() =>
        Compilation ?? throw new InvalidOperationException(
            $"No source compilation is available (target type is {TargetType}).");

    /// <summary>
    /// Gets the active obfuscation settings.
    /// </summary>
    public ObfySettings Settings { get; init; } = new();

    /// <summary>
    /// Gets the accumulated statistics from all obfuscators.
    /// </summary>
    public ObfuscationStatistics Statistics { get; } = new();

    /// <summary>
    /// Gets the symbol mapping (original name -> obfuscated name).
    /// Used for debugging and symbol map generation.
    /// </summary>
    public Dictionary<string, string> SymbolMap { get; } = new();

    /// <summary>
    /// Set when the anti-tamper type was injected. The assembly writer uses presence (not a token)
    /// as the signal to patch the integrity-hash blob after the module is written. Null when
    /// anti-tamper did not run.
    /// </summary>
    public AntiTamperMetadata? AntiTamperMetadata { get; set; }

    /// <summary>
    /// Set when method-body encryption was injected. The writer XOR-encrypts IL after RVAs are known.
    /// </summary>
    public MethodEncryptionMetadata? MethodEncryptionMetadata { get; set; }

    /// <summary>
    /// Set when <see cref="VirtualizationSettings.NativeVm"/> is active. Carries the encrypted VM
    /// bytecode and metadata (<c>ONV1</c>) to be embedded inside the native host overlay instead of the PE.
    /// </summary>
    internal NativeVmPayload? NativeVmPayload { get; set; }

    /// <summary>
    /// Per-build randomized magic, table nonces, and 32-byte key mask used by non-JIT-hook
    /// <see cref="MethodEncryptionObfuscator"/> runs and forwarded to packers.
    /// </summary>
    internal MethodEncryptionBuildParams? MethodEncryptionParams { get; set; }

    /// <summary>
    /// Per-build 16-byte marker preceding the 32-byte pinned host binding hash slot inside
    /// <c>&lt;AntiTamperBlob&gt;._hostBlob</c> when native-packed anti-tamper is active.
    /// </summary>
    internal byte[]? AntiTamperHostDigestMarker { get; set; }

    /// <summary>
    /// Original Webcil WASM container metadata when the input assembly was unwrapped from a <c>.wasm</c>
    /// container. When non-null, <see cref="Services.AssemblyProcessor"/> wraps the saved PE back into Webcil <c>.wasm</c>.
    /// </summary>
    public WebcilMetadata? WebcilMetadata { get; set; }

    /// <summary>
    /// Path of the remapped private Portable PDB written during save when
    /// <see cref="MetadataSettings.EmitPrivatePdb"/> is enabled and a sibling input PDB was present.
    /// </summary>
    public string? PrivatePdbPath { get; set; }

    /// <summary>
    /// Injected <c>Obfy.Runtime</c> helper types and their flatten/rename/encrypt policy.
    /// Lookups walk <see cref="TypeDef.DeclaringType"/>. Unregistered <c>Obfy.Runtime</c> types
    /// (including nested types of helpers) do not flatten or encrypt IL. Mutate only through
    /// <see cref="RuntimeInjection.Register"/>.
    /// </summary>
    public IReadOnlyDictionary<TypeDef, RuntimeHelperOptions> InjectedHelpers => InjectedHelperMap;

    internal Dictionary<TypeDef, RuntimeHelperOptions> InjectedHelperMap { get; } = new();

    /// <summary>
    /// Gets or sets the input file path.
    /// </summary>
    public string? InputPath { get; set; }

    /// <summary>
    /// Gets or sets the output file path.
    /// </summary>
    public string? OutputPath { get; set; }

    /// <summary>
    /// Additional directories probed by dependency embedding (e.g. original input folders during a merge).
    /// </summary>
    internal List<string> DependencySearchDirectories { get; } = new();

    /// <summary>
    /// Manifest of embedded dependency resources populated by <see cref="DependencyEmbeddingObfuscator"/>
    /// so closed-set processing can re-embed already-obfuscated dependency bytes before saving the host module.
    /// </summary>
    internal EmbeddedDependencyManifest? EmbeddedDependencies { get; set; }

    /// <summary>
    /// Gets the list of items skipped during obfuscation.
    /// </summary>
    public List<SkippedItem> SkippedItems { get; } = new();

    /// <summary>
    /// Gets non-fatal warnings raised during obfuscation (e.g. a protection that cannot take effect
    /// for certain deployment models). Surfaced to the user so protections never silently do nothing.
    /// </summary>
    public List<string> Warnings { get; } = new();

    /// <summary>
    /// Gets the processing time entries for each obfuscator.
    /// </summary>
    public List<ProcessingTimeEntry> ProcessingTimes { get; } = new();

    /// <summary>
    /// Summary of frameworks automatically detected and preserved (rename-only) during symbol renaming.
    /// </summary>
    public List<DetectedFrameworkSummary> DetectedFrameworks { get; } = new();

    /// <summary>
    /// Pre-flight reflection / compatibility risks detected in this module.
    /// </summary>
    public List<ReflectionRiskFinding> ReflectionRisks { get; } = new();

    /// <summary>
    /// Tracks whether <see cref="ObfuscationPipeline"/> has already warned about enabled obfuscators
    /// that do not apply to <see cref="TargetType"/>, preventing duplicate warnings across phased runs.
    /// </summary>
    internal bool InapplicableTechniquesWarned { get; set; }

    /// <summary>
    /// Tracks whether <see cref="MetadataRemovalObfuscator"/> pruned one or more metadata definitions
    /// so <see cref="Services.AssemblyProcessor"/> compacts definition tables instead of padding removed RIDs.
    /// </summary>
    internal bool MetadataPruned { get; set; }

    /// <summary>
    /// Tracks whether <see cref="MetadataRemovalObfuscator"/> stripped one or more literal field rows
    /// without pruning types or methods so <see cref="Services.AssemblyProcessor"/> clears only
    /// <see cref="dnlib.DotNet.Writer.MetadataFlags.PreserveFieldRids"/>.
    /// </summary>
    internal bool FieldMetadataPruned { get; set; }

    /// <summary>
    /// Methods replaced with pre-JIT native <c>calli</c> stubs by <see cref="NativeOffloadObfuscator"/>.
    /// Downstream IL passes (virtualization, method encryption, control flow, in-memory IL hashing) skip these stubs.
    /// </summary>
    internal HashSet<MethodDef> OffloadedNativeMethods { get; } = new();

    /// <summary>
    /// Cached set of methods eligible for pre-JIT native offloading, shared across earlier passes
    /// (P11/P18/P20/P22/P24) so they leave eligible leaf kernels untouched for <see cref="NativeOffloadObfuscator"/>.
    /// </summary>
    internal HashSet<MethodDef>? NativeOffloadEligibleMethods { get; set; }

    /// <summary>
    /// Cached VM candidate selection plan shared across <see cref="StringEncryptionObfuscator"/>,
    /// <see cref="ConstantEncryptionObfuscator"/>, and <see cref="VirtualizationObfuscator"/>.
    /// </summary>
    internal VirtualizationObfuscator.VmSelectionPlan? VmSelectionPlan { get; set; }

    /// <summary>
    /// Fallback literal encryption hooks used if any method skipped for VM virtualization drops out at final encode.
    /// </summary>
    internal StringEncryptionObfuscator.PendingFallback? StringEncryptionFallback { get; set; }

    internal ConstantEncryptionObfuscator.PendingFallback? ConstantEncryptionFallback { get; set; }

    private byte[]? _integrityBridgeSecret;

    /// <summary>
    /// 32-byte CSPRNG bridge secret shared between key-emitting encryption passes (P10/P11/P15) and
    /// <see cref="AntiTamperObfuscator"/> (P22). Lazily created only when anti-tamper is active for
    /// the current runtime profile.
    /// </summary>
    internal byte[]? IntegrityBridgeSecret
    {
        get
        {
            if (_integrityBridgeSecret is null &&
                Settings.Protection.AntiTamper.Enabled &&
                !Utilities.RuntimeProfileGating.BlocksAntiTamper(Settings.RuntimeProfile))
            {
                _integrityBridgeSecret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            }

            return _integrityBridgeSecret;
        }
    }

    /// <summary>
    /// Decryptor <c>(.cctor, keyField)</c> pairs created before P22 whose keys were masked with
    /// <see cref="IntegrityBridgeSecret"/> and must be wired to <c>&lt;AntiTamper&gt;::UnmaskKey</c>.
    /// </summary>
    internal List<(MethodDef Cctor, FieldDef KeyField)> IntegrityBoundKeyFields { get; } = new();

    /// <summary>
    /// <c>&lt;AntiTamper&gt;::UnmaskKey</c> method emitted at P22 when bridge mode is active, so
    /// deferred <c>PendingFallback</c> decryptors created at P24 can still bind their key to the bridge.
    /// </summary>
    internal MethodDef? AntiTamperUnmaskMethod { get; set; }

    /// <summary>
    /// Tracks injected <c>&lt;ResourceDecryptor&gt;..cctor</c> per module so symbol renaming
    /// can inspect or update the decryptor table for derived <c>.resources</c> names.
    /// </summary>
    internal Dictionary<ModuleDef, MethodDef> ResourceDecryptorCctors { get; } = new();

    /// <summary>
    /// Tracks per-module callbacks registered by <see cref="ResourceEncryptionObfuscator"/> so
    /// symbol renaming can re-encrypt derived <c>.resources</c> under their new names and update
    /// the salted 64-bit hash table in <c>&lt;ResourceDecryptor&gt;..cctor</c>.
    /// </summary>
    internal Dictionary<ModuleDef, Action<string, string>> ResourceRenameCallbacks { get; } = new();

    /// <summary>
    /// XAML-referenced type full names propagated across a closed set. Honored by
    /// <see cref="SymbolRenamingObfuscator"/> only so string/constant/control-flow protections
    /// still apply to these types.
    /// </summary>
    public HashSet<string> XamlExcludedTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a context for assembly obfuscation.
    /// </summary>
    public static PipelineContext ForAssembly(ModuleDef module, ObfySettings settings)
    {
        return new PipelineContext
        {
            TargetType = TargetType.Assembly,
            Module = module,
            Settings = settings
        };
    }

    /// <summary>
    /// Creates a context for source code obfuscation.
    /// </summary>
    public static PipelineContext ForSourceCode(CSharpCompilation compilation, ObfySettings settings)
    {
        return new PipelineContext
        {
            TargetType = TargetType.SourceCode,
            Compilation = compilation,
            Settings = settings
        };
    }
}

/// <summary>
/// Records the encryption key and resource mapping produced by <see cref="DependencyEmbeddingObfuscator"/>
/// so closed-set processing can re-encode obfuscated dependency assemblies before saving the host.
/// </summary>
internal sealed record EmbeddedDependencyManifest(
    byte[] Key,
    Dictionary<string, string> SimpleNameToResourceName);
