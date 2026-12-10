using Obfy.Core.Models;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Utilities;

/// <summary>
/// Disables PE/kernel32 protections (method IL encryption, anti-dump), anti-tamper, AssemblyResolve
/// embedding, native packing, and the managed VM on NativeAOT, Unity IL2CPP, and Blazor WASM.
/// Anti-debug stays enabled but omits kernel32 P/Invoke (see <c>AntiDebugObfuscator</c>).
/// <see cref="Apply(ObfySettings, ICollection{string})"/> mutates the working clone of <see cref="ObfySettings"/>
/// (callers are cloned first by <c>SettingsPreparer</c>) and records report warnings.
/// </summary>
public static class RuntimeProfileGating
{
    public static bool AllowsPeMutation(RuntimeProfile profile) =>
        profile is RuntimeProfile.Default;

    public static bool AllowsAntiTamper(RuntimeProfile profile) =>
        profile is RuntimeProfile.Default;

    public static bool AllowsManagedVm(RuntimeProfile profile) =>
        profile is RuntimeProfile.Default;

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

        var label = Describe(settings.RuntimeProfile);

        if (!AllowsPeMutation(settings.RuntimeProfile))
        {
            if (settings.Protection.MethodEncryption)
            {
                settings.Protection.MethodEncryption = false;
                warnings.Add(
                    $"Method encryption disabled for {label}: it uses kernel32 VirtualProtect and is not safe on this runtime.");
            }

            if (settings.Protection.AntiDump)
            {
                settings.Protection.AntiDump = false;
                warnings.Add(
                    $"Anti-dump disabled for {label}: PE wipe and MiniDumpWriteDump patch via kernel32/dbghelp are not safe on this runtime.");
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

        if (!AllowsPeMutation(settings.RuntimeProfile) && settings.Packing.Enabled)
        {
            settings.Packing.Enabled = false;
            warnings.Add(
                $"Native packing disabled for {label}: it emits a framework-dependent host that is not used on this runtime.");
        }

        if (!AllowsManagedVm(settings.RuntimeProfile) && settings.Virtualization.Enabled)
        {
            settings.Virtualization.Enabled = false;
            warnings.Add(
                $"Virtualization disabled for {label}: the managed VM uses MethodBase.Invoke and is not supported on this runtime.");
        }
    }
}
