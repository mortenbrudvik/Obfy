using Obfy.Core.Models;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Utilities;

/// <summary>
/// Disables PE/kernel32 protections (method IL encryption, anti-dump, anti-metadata PE hardening,
/// unmanaged RVA pointer strings), anti-tamper, AssemblyResolve embedding, and native packing on
/// NativeAOT, Unity IL2CPP, and Blazor WASM.
/// Anti-debug stays enabled but omits kernel32 P/Invoke (see <c>AntiDebugObfuscator</c>), and the
/// managed VM stays enabled using reflection-free static IL dispatchers.
/// <see cref="Apply(ObfySettings, ICollection{string})"/> mutates the working clone of <see cref="ObfySettings"/>
/// (callers are cloned first by <c>SettingsPreparer</c>) and records report warnings.
/// </summary>
public static class RuntimeProfileGating
{
    public static bool AllowsPeMutation(RuntimeProfile profile) =>
        profile is RuntimeProfile.Default;

    public static bool AllowsAntiTamper(RuntimeProfile profile) =>
        profile is RuntimeProfile.Default;

    public static bool AllowsManagedVm(RuntimeProfile profile) => true;

    public static bool AllowsKernel32PInvoke(RuntimeProfile profile) =>
        profile is RuntimeProfile.Default;

    public static bool BlocksPeProtections(RuntimeProfile profile) => !AllowsPeMutation(profile);

    public static bool BlocksAntiTamper(RuntimeProfile profile) => !AllowsAntiTamper(profile);

    public static bool BlocksAssemblyResolve(RuntimeProfile profile) => !AllowsPeMutation(profile);

    public static string Describe(RuntimeProfile profile) => profile switch
    {
        RuntimeProfile.NativeAot => "NativeAOT",
        RuntimeProfile.UnityIl2Cpp => "Unity IL2CPP",
        RuntimeProfile.BlazorWasm => "Blazor WebAssembly",
        _ => profile.ToString()
    };

    public static void Apply(ObfySettings settings, PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Apply(settings, context.Warnings);
    }

    public static void Apply(ObfySettings settings, ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(warnings);

        if (settings.Protection.ProxyExternalCalls && !settings.Protection.ReferenceProxy)
        {
            warnings.Add(
                "protection.proxyExternalCalls is ignored unless protection.referenceProxy is true.");
        }

        if (settings.Protection.LazyMethodEncryption && !settings.Protection.MethodEncryption)
        {
            warnings.Add(
                "protection.lazyMethodEncryption is ignored unless protection.methodEncryption is true.");
        }

        if (settings.Protection.JitHookMethodEncryption && !settings.Protection.MethodEncryption)
        {
            warnings.Add(
                "protection.jitHookMethodEncryption is ignored unless protection.methodEncryption is true.");
        }
        else if (settings.Protection.JitHookMethodEncryption &&
                 AllowsPeMutation(settings.RuntimeProfile) &&
                 (!settings.Packing.Enabled || !settings.Packing.IsNative))
        {
            settings.Protection.JitHookMethodEncryption = false;
            warnings.Add(
                "protection.jitHookMethodEncryption requires native packing (packing.enabled=true with a native RID: win-x64, win-arm64, linux-x64, or osx-arm64); falling back to managed method encryption.");
        }

        if (settings.Protection.AntiDebugStealth && !settings.Protection.AntiDebug)
        {
            warnings.Add(
                "protection.antiDebugStealth is ignored unless protection.antiDebug is true.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Protection.Rasp.DebugCallback) && !settings.Protection.AntiDebug)
        {
            warnings.Add(
                "protection.rasp.debugCallback is ignored unless protection.antiDebug is true.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Protection.Rasp.TamperCallback) && !settings.Protection.AntiTamper.Enabled)
        {
            warnings.Add(
                "protection.rasp.tamperCallback is ignored unless protection.antiTamper.enabled is true.");
        }

        if (string.IsNullOrWhiteSpace(settings.Protection.Rasp.ExpirationDateUtc) &&
            (!string.IsNullOrWhiteSpace(settings.Protection.Rasp.ExpirationCallback) ||
             !string.IsNullOrWhiteSpace(settings.Protection.Rasp.ExpirationWarningCallback) ||
             settings.Protection.Rasp.ExpirationWarningDays > 0))
        {
            warnings.Add(
                "protection.rasp expiration callback/warning settings are ignored unless protection.rasp.expirationDateUtc is set.");
        }

        var label = Describe(settings.RuntimeProfile);

        if (!AllowsPeMutation(settings.RuntimeProfile))
        {
            if (settings.StringEncryption.UnmanagedStrings)
            {
                settings.StringEncryption.UnmanagedStrings = false;
                warnings.Add(
                    $"Unmanaged string decryption disabled for {label}: unmanaged pointer string constructors and HasFieldRVA blobs are not supported on this runtime.");
            }

            if (settings.Protection.MethodEncryption)
            {
                settings.Protection.MethodEncryption = false;
                warnings.Add(
                    $"Method encryption disabled for {label}: it uses kernel32 VirtualProtect and is not safe on this runtime.");
            }

            if (settings.Protection.JitHookMethodEncryption)
            {
                settings.Protection.JitHookMethodEncryption = false;
                warnings.Add(
                    $"JIT-hook method encryption disabled for {label}: it hooks CoreCLR clrjit in the native host and is not supported on this runtime.");
            }

            if (settings.Protection.AntiDump)
            {
                settings.Protection.AntiDump = false;
                warnings.Add(
                    $"Anti-dump disabled for {label}: PE wipe and MiniDumpWriteDump patch via kernel32/dbghelp are not safe on this runtime.");
            }

            if (settings.Protection.AntiMetadataAnalysis)
            {
                settings.Protection.AntiMetadataAnalysis = false;
                warnings.Add(
                    $"Anti-metadata analysis disabled for {label}: PE and CLI metadata mutations are not supported on this runtime.");
            }

            if (settings.Protection.NativeOffload)
            {
                settings.Protection.NativeOffload = false;
                warnings.Add(
                    $"Native offloading disabled for {label}: pre-JIT x64 W^X machine-code execution requires the Default runtime profile.");
            }
        }

        if (!AllowsAntiTamper(settings.RuntimeProfile) && settings.Protection.AntiTamper.Enabled)
        {
            settings.Protection.AntiTamper.Enabled = false;
            warnings.Add(
                $"Anti-tamper disabled for {label}: runtime integrity checking cannot hash an IL DLL on disk on this runtime.");
        }

        if (BlocksAssemblyResolve(settings.RuntimeProfile) && settings.DependencyEmbedding.Enabled)
        {
            settings.DependencyEmbedding.Enabled = false;
            warnings.Add(
                $"Dependency embedding disabled for {label}: AssemblyResolve is not available on this runtime.");
        }

        if (!AllowsPeMutation(settings.RuntimeProfile))
        {
            if (settings.Packing.Enabled)
            {
                settings.Packing.Enabled = false;
                settings.Packing.SelfContained = false;
                settings.Packing.SingleFileBundle = false;
                warnings.Add(
                    $"Native packing disabled for {label}: it emits a framework-dependent host that is not used on this runtime.");
            }
            else if (settings.Packing.SingleFileBundle)
            {
                settings.Packing.SingleFileBundle = false;
            }
        }

        if (settings.Packing.Enabled && settings.Packing.SelfContained && !settings.Packing.IsNative)
        {
            settings.Packing.SelfContained = false;
            warnings.Add(
                "Self-contained native packing requires a native RID (win-x64, win-arm64, linux-x64, osx-arm64), not 'portable'; disabling packing.selfContained.");
        }

        if (settings.Packing.SingleFileBundle &&
            (!settings.Packing.Enabled || !settings.Packing.IsNative || !settings.Packing.SelfContained))
        {
            settings.Packing.SingleFileBundle = false;
            warnings.Add(
                "Single-file native bundle (packing.singleFileBundle) requires self-contained native packing (packing.enabled=true, packing.selfContained=true, native RID); disabling packing.singleFileBundle.");
        }

        if (settings.Packing.PolymorphicKeySchedule &&
            (!AllowsPeMutation(settings.RuntimeProfile) || !settings.Packing.Enabled || !settings.Packing.IsNative))
        {
            settings.Packing.PolymorphicKeySchedule = false;
            warnings.Add(
                "Polymorphic native key schedule (packing.polymorphicKeySchedule) requires native packing (packing.enabled=true with a native RID); disabling packing.polymorphicKeySchedule.");
        }

        if (settings.Virtualization.NativeVm)
        {
            if (!settings.Virtualization.Enabled)
            {
                warnings.Add(
                    "virtualization.nativeVm is ignored unless virtualization.enabled is true.");
            }
            else if (!AllowsPeMutation(settings.RuntimeProfile) || !settings.Packing.Enabled || !settings.Packing.IsNative)
            {
                settings.Virtualization.NativeVm = false;
                warnings.Add(
                    "Native-hosted VM (virtualization.nativeVm) requires Default runtime profile and native packing (packing.enabled=true with a native RID); falling back to managed Tier-3 VM.");
            }
        }

        if (settings.RuntimeProfile == RuntimeProfile.BlazorWasm)
        {
            if (settings.StringEncryption.Enabled &&
                !settings.StringEncryption.InlineStrings &&
                settings.StringEncryption.Algorithm == EncryptionAlgorithm.Aes256)
            {
                settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
                warnings.Add(
                    $"String encryption switched from AES-256 to XOR for {label}: System.Security.Cryptography.Aes is not supported on browser-wasm.");
            }

            if (settings.ConstantEncryption.Enabled &&
                settings.ConstantEncryption.Algorithm == EncryptionAlgorithm.Aes256)
            {
                settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Xor;
                warnings.Add(
                    $"Constant encryption switched from AES-256 to XOR for {label}: System.Security.Cryptography.Aes is not supported on browser-wasm.");
            }

            if (settings.ResourceEncryption.Enabled &&
                settings.ResourceEncryption.Algorithm == EncryptionAlgorithm.Aes256)
            {
                settings.ResourceEncryption.Algorithm = EncryptionAlgorithm.Xor;
                warnings.Add(
                    $"Resource encryption switched from AES-256 to XOR for {label}: System.Security.Cryptography.Aes is not supported on browser-wasm.");
            }
        }

        if (settings.SymbolRenaming.Enabled && settings.SymbolRenaming.RewriteXaml)
        {
            if (settings.RuntimeProfile is RuntimeProfile.UnityIl2Cpp or RuntimeProfile.BlazorWasm)
            {
                settings.SymbolRenaming.RewriteXaml = false;
                warnings.Add(
                    $"XAML/BAML rewriting disabled for {label}: XAML/BAML rewriting is not applicable on this runtime.");
            }
            else if (settings.RuntimeProfile == RuntimeProfile.NativeAot)
            {
                warnings.Add(
                    $"XAML/BAML rewriting on {label}: WinUI .xbf binary resources are not rewritten by RewriteXaml; keep PreserveXaml or explicit exclusions for .xbf-referenced types.");
            }
        }
    }
}
