using System.CommandLine;

namespace Obfy.Console;

/// <summary>
/// Declarative CLI options and arguments for the root <c>obfy</c> command.
/// </summary>
internal sealed record CliOptions(
    Argument<FileInfo[]> InputArgument,
    Option<DirectoryInfo?> OutputOption,
    Option<FileInfo?> ConfigOption,
    Option<string> LevelOption,
    Option<bool> StringEncryptOption,
    Option<bool> ControlFlowOption,
    Option<bool> RenameOption,
    Option<bool> AntiDebugOption,
    Option<bool> AntiTamperOption,
    Option<bool> AntiDecompilerOption,
    Option<bool> AntiDumpOption,
    Option<bool> ReferenceProxyOption,
    Option<bool> ProxyExternalOption,
    Option<bool> EncryptMethodsOption,
    Option<bool> NoStringEncryptOption,
    Option<bool> NoRenameOption,
    Option<bool> NoControlFlowOption,
    Option<bool> StripMetadataOption,
    Option<bool> EncryptResourcesOption,
    Option<bool> EncryptConstantsOption,
    Option<bool> PreservePublicOption,
    Option<FileInfo?> MapOption,
    Option<FileInfo?> ReportOption,
    Option<bool> DryRunOption,
    Option<bool> VerboseOption,
    Option<bool> NoLogoOption,
    Option<bool> MergeOption,
    Option<bool> InternalizeOption,
    Option<string?> WatermarkIdOption,
    Option<bool> VirtualizeOption,
    Option<bool> NativeVmOption,
    Option<bool> PolymorphicHostOption,
    Option<bool> IncrementalOption,
    Option<DirectoryInfo?> PrivatePdbOption,
    Option<bool> AnalyzeOption,
    Option<string?> RaspDebugCallbackOption,
    Option<string?> RaspTamperCallbackOption,
    Option<string?> RaspExpirationCallbackOption,
    Option<bool> RaspSuppressDefaultOption,
    Option<string?> ExpiresOption,
    Option<bool> ReproducibleOption,
    Option<string?> SeedOption)
{
    public static CliOptions Create() => new(
        InputArgument: new Argument<FileInfo[]>("input")
        {
            Description = "Input files to obfuscate (DLL, EXE, .cs, .sln, .slnx, or project files)",
            Arity = ArgumentArity.OneOrMore
        },
        OutputOption: new Option<DirectoryInfo?>("--output", "-o")
        {
            Description = "Output directory for obfuscated files"
        },
        ConfigOption: new Option<FileInfo?>("--config", "-c")
        {
            Description = "Path to JSON configuration file"
        },
        LevelOption: new Option<string>("--level", "-l")
        {
            Description = "Obfuscation level: minimal, standard, aggressive, or custom",
            DefaultValueFactory = _ => "standard"
        },
        StringEncryptOption: new Option<bool>("--string-encrypt")
        {
            Description = "Enable string encryption"
        },
        ControlFlowOption: new Option<bool>("--control-flow")
        {
            Description = "Enable control flow obfuscation"
        },
        RenameOption: new Option<bool>("--rename")
        {
            Description = "Enable symbol renaming"
        },
        AntiDebugOption: new Option<bool>("--anti-debug")
        {
            Description = "Enable anti-debugging protection"
        },
        AntiTamperOption: new Option<bool>("--anti-tamper")
        {
            Description = "Enable anti-tamper protection"
        },
        AntiDecompilerOption: new Option<bool>("--anti-decompiler")
        {
            Description = "Enable anti-decompiler protection"
        },
        AntiDumpOption: new Option<bool>("--anti-dump")
        {
            Description = "Enable anti-dump protection"
        },
        ReferenceProxyOption: new Option<bool>("--reference-proxy")
        {
            Description = "Enable reference proxy"
        },
        ProxyExternalOption: new Option<bool>("--proxy-external")
        {
            Description = "Also proxy selected out-of-module calls (enables --reference-proxy). Skips compiler and interop types (including nested types), pointers, by-refs, generics, varargs and constructors. A known value-type instance call is proxied by reference; an unknown receiver or callvirt on a value type stays direct."
        },
        EncryptMethodsOption: new Option<bool>("--encrypt-methods")
        {
            Description = "Encrypt method IL in the PE image"
        },
        NoStringEncryptOption: new Option<bool>("--no-string-encryption")
        {
            Description = "Disable string encryption"
        },
        NoRenameOption: new Option<bool>("--no-symbol-renaming")
        {
            Description = "Disable symbol renaming"
        },
        NoControlFlowOption: new Option<bool>("--no-control-flow")
        {
            Description = "Disable control flow obfuscation"
        },
        StripMetadataOption: new Option<bool>("--strip-metadata")
        {
            Description = "Remove debug metadata"
        },
        EncryptResourcesOption: new Option<bool>("--encrypt-resources")
        {
            Description = "Enable resource encryption"
        },
        EncryptConstantsOption: new Option<bool>("--encrypt-constants")
        {
            Description = "Enable constant encryption"
        },
        PreservePublicOption: new Option<bool>("--preserve-public")
        {
            Description = "Preserve public API names"
        },
        MapOption: new Option<FileInfo?>("--map")
        {
            Description = "Output symbol mapping to file"
        },
        ReportOption: new Option<FileInfo?>("--report")
        {
            Description = "Generate obfuscation report (HTML or JSON based on extension)"
        },
        DryRunOption: new Option<bool>("--dry-run")
        {
            Description = "Analyze only, don't write output"
        },
        VerboseOption: new Option<bool>("--verbose", "-v")
        {
            Description = "Enable verbose output"
        },
        NoLogoOption: new Option<bool>("--no-logo")
        {
            Description = "Suppress the banner"
        },
        MergeOption: new Option<bool>("--merge")
        {
            Description = "Merge all input assemblies into one before obfuscating"
        },
        InternalizeOption: new Option<bool>("--internalize")
        {
            Description = "Make merged types internal (improves obfuscation)",
            DefaultValueFactory = _ => true
        },
        WatermarkIdOption: new Option<string?>("--watermark-id")
        {
            Description = "Enable watermarking and set watermark.id (trimmed; whitespace-only is an error)"
        },
        VirtualizeOption: new Option<bool>("--virtualize")
        {
            Description = "Enable Tier-3 polymorphic IL virtualization across all runtime profiles via reflection-free static IL dispatch (supports catch/finally/fault/filter EH, reference-type .ctor, Nullable<T>, IntPtr/UIntPtr, direct open generics, and rolling keystream; skips ref struct, byref returns, and compound open generics)"
        },
        NativeVmOption: new Option<bool>("--native-vm")
        {
            Description = "Host the VM interpreter core inside Obfy.NativeHost (enables virtualization.enabled, virtualization.nativeVm, and packing.polymorphicKeySchedule; requires native packing)"
        },
        PolymorphicHostOption: new Option<bool>("--polymorphic-host")
        {
            Description = "Enable per-build randomized 64-byte key-schedule bytecode in Obfy.NativeHost (packing.polymorphicKeySchedule; requires native packing)"
        },
        IncrementalOption: new Option<bool>("--incremental")
        {
            Description = "Skip re-obfuscation when input and settings are unchanged"
        },
        PrivatePdbOption: new Option<DirectoryInfo?>("--private-pdb")
        {
            Description = "Emit remapped private Portable PDBs into the specified directory (requires sibling input .pdb)"
        },
        AnalyzeOption: new Option<bool>("--analyze")
        {
            Description = "Run pre-flight framework auto-detection and reflection risk analysis without modifying outputs"
        },
        RaspDebugCallbackOption: new Option<string?>("--rasp-debug-callback")
        {
            Description = "Static RASP callback method (Namespace.Type.Method or Type.Method) invoked on anti-debug detection"
        },
        RaspTamperCallbackOption: new Option<string?>("--rasp-tamper-callback")
        {
            Description = "Static RASP callback method invoked on anti-tamper detection"
        },
        RaspExpirationCallbackOption: new Option<string?>("--rasp-expiration-callback")
        {
            Description = "Static RASP callback method invoked on shelf-life expiration or clock rollback"
        },
        RaspSuppressDefaultOption: new Option<bool>("--rasp-suppress-default")
        {
            Description = "Suppress default termination/exception after a void RASP callback returns"
        },
        ExpiresOption: new Option<string?>("--expires")
        {
            Description = "Opt-in ISO-8601 UTC shelf-life expiration date or timestamp (e.g. 2027-01-31 or 2027-01-31T23:59:59Z)"
        },
        ReproducibleOption: new Option<bool>("--reproducible")
        {
            Description = "Enable deterministic reproducible builds (identical input + settings/seed produce byte-identical outputs)"
        },
        SeedOption: new Option<string?>("--seed")
        {
            Description = "Explicit deterministic seed string for reproducible builds (implies --reproducible)"
        });
}
