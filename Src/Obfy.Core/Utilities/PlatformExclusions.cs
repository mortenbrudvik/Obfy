using dnlib.DotNet;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Platform-specific exclusion patterns shared by runtime profile preparation, solution hints, and the wizard.
/// </summary>
public static class PlatformExclusions
{
    /// <summary>
    /// Unity engine namespaces to exclude from renaming.
    /// </summary>
    public static readonly IReadOnlyList<string> UnityNamespaces =
    [
        "UnityEngine",
        "UnityEngine.*",
        "Unity",
        "Unity.*"
    ];

    /// <summary>
    /// Unity attributes whose annotated fields, properties, or methods must keep their names for engine binding.
    /// </summary>
    public static readonly IReadOnlyList<string> UnityAttributes =
    [
        "UnityEngine.SerializeField",
        "UnityEngine.SerializeReference",
        "UnityEngine.ContextMenu",
        "UnityEngine.RuntimeInitializeOnLoadMethodAttribute",
        "UnityEngine.Networking.CommandAttribute",
        "UnityEngine.Networking.ClientRpcAttribute"
    ];

    /// <summary>
    /// Unity <c>MonoBehaviour</c> / <c>ScriptableObject</c> magic lifecycle message methods invoked by name.
    /// </summary>
    public static readonly IReadOnlyList<string> UnityLifecycleMethods =
    [
        "Awake",
        "Start",
        "Update",
        "FixedUpdate",
        "LateUpdate",
        "OnEnable",
        "OnDisable",
        "OnDestroy",
        "OnApplicationQuit",
        "OnApplicationPause",
        "OnApplicationFocus",
        "OnValidate",
        "Reset",
        "OnGUI",
        "OnDrawGizmos",
        "OnDrawGizmosSelected",
        "OnBecameVisible",
        "OnBecameInvisible",
        "OnTriggerEnter",
        "OnTriggerExit",
        "OnTriggerStay",
        "OnTriggerEnter2D",
        "OnTriggerExit2D",
        "OnTriggerStay2D",
        "OnCollisionEnter",
        "OnCollisionExit",
        "OnCollisionStay",
        "OnCollisionEnter2D",
        "OnCollisionExit2D",
        "OnCollisionStay2D",
        "OnPointerClick",
        "OnPointerDown",
        "OnPointerUp"
    ];

    /// <summary>
    /// Blazor component and JS interop namespaces to exclude from renaming.
    /// </summary>
    public static readonly IReadOnlyList<string> BlazorNamespaces =
    [
        "Microsoft.AspNetCore.Components",
        "Microsoft.AspNetCore.Components.*",
        "Microsoft.JSInterop",
        "Microsoft.JSInterop.*"
    ];

    /// <summary>
    /// Blazor component and JS interop attributes whose annotated members/types must preserve their names.
    /// </summary>
    public static readonly IReadOnlyList<string> BlazorAttributes =
    [
        "Microsoft.AspNetCore.Components.ParameterAttribute",
        "Microsoft.AspNetCore.Components.CascadingParameterAttribute",
        "Microsoft.AspNetCore.Components.InjectAttribute",
        "Microsoft.AspNetCore.Components.SupplyParameterFromQueryAttribute",
        "Microsoft.AspNetCore.Components.SupplyParameterFromFormAttribute",
        "Microsoft.AspNetCore.Components.RouteAttribute",
        "Microsoft.JSInterop.JSInvokableAttribute"
    ];

    /// <summary>
    /// Blazor component lifecycle methods invoked by the framework or generated Razor render code.
    /// </summary>
    public static readonly IReadOnlyList<string> BlazorLifecycleMethods =
    [
        "BuildRenderTree",
        "OnInitialized",
        "OnInitializedAsync",
        "OnParametersSet",
        "OnParametersSetAsync",
        "OnAfterRender",
        "OnAfterRenderAsync",
        "SetParametersAsync",
        "ShouldRender"
    ];

    /// <summary>
    /// ASP.NET Core MVC attributes to exclude (matches <c>ConfigurationWizard.ApplyUseCaseDefaults</c>).
    /// </summary>
    public static readonly IReadOnlyList<string> AspNetMvcAttributes =
    [
        "Microsoft.AspNetCore.Mvc.RouteAttribute",
        "Microsoft.AspNetCore.Mvc.ApiControllerAttribute",
        "Microsoft.AspNetCore.Mvc.HttpGetAttribute",
        "Microsoft.AspNetCore.Mvc.HttpPostAttribute",
        "Microsoft.AspNetCore.Mvc.HttpPutAttribute",
        "Microsoft.AspNetCore.Mvc.HttpDeleteAttribute"
    ];

    private static readonly HashSet<string> UnityLifecycleMethodSet =
        new(UnityLifecycleMethods, StringComparer.Ordinal);

    private static readonly HashSet<string> BlazorLifecycleMethodSet =
        new(BlazorLifecycleMethods, StringComparer.Ordinal);

    private static readonly HashSet<string> UnityBaseTypeNames = new(StringComparer.Ordinal)
    {
        "UnityEngine.MonoBehaviour",
        "UnityEngine.ScriptableObject",
        "UnityEngine.Behaviour",
        "UnityEngine.Component",
        "UnityEngine.Object"
    };

    private static readonly HashSet<string> BlazorBaseTypeNames = new(StringComparer.Ordinal)
    {
        "Microsoft.AspNetCore.Components.ComponentBase",
        "Microsoft.AspNetCore.Components.LayoutComponentBase",
        "Microsoft.AspNetCore.Components.OwningComponentBase",
        "Microsoft.AspNetCore.Components.OwningComponentBase`1"
    };

    private const string BlazorRouteAttribute = "Microsoft.AspNetCore.Components.RouteAttribute";
    private const string BlazorComponentInterface = "Microsoft.AspNetCore.Components.IComponent";

    /// <summary>
    /// Merges automatic framework namespace exclusions for <see cref="RuntimeProfile.UnityIl2Cpp"/> and
    /// <see cref="RuntimeProfile.BlazorWasm"/> into <paramref name="settings"/> in place, preserving all
    /// existing user exclusions and deduplicating case-insensitively.
    /// Member-level lifecycle/attribute name preservation is scoped strictly to symbol renaming via
    /// <see cref="ShouldPreserveMemberNameForProfile"/> so method bodies continue to receive all other protections.
    /// </summary>
    public static void ApplyProfileExclusions(ObfySettings settings, ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _ = warnings;

        if (settings.Exclusions is null)
            return;

        settings.Exclusions.Namespaces ??= new List<string>();

        switch (settings.RuntimeProfile)
        {
            case RuntimeProfile.UnityIl2Cpp:
                MergeUniqueIgnoreCase(settings.Exclusions.Namespaces, UnityNamespaces);
                break;

            case RuntimeProfile.BlazorWasm:
                MergeUniqueIgnoreCase(settings.Exclusions.Namespaces, BlazorNamespaces);
                break;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="type"/> belongs to a Unity or Blazor framework
    /// namespace whose type names must be preserved during symbol renaming for <paramref name="profile"/>.
    /// User components (such as Razor <c>[Route]</c> pages) are not excluded here so their type names and
    /// bodies remain eligible for obfuscation.
    /// </summary>
    public static bool ShouldPreserveTypeNameForProfile(TypeDef? type, RuntimeProfile profile)
    {
        if (type is null)
            return false;

        var namespaces = profile switch
        {
            RuntimeProfile.UnityIl2Cpp => UnityNamespaces,
            RuntimeProfile.BlazorWasm => BlazorNamespaces,
            _ => null
        };

        if (namespaces is null)
            return false;

        for (var current = type; current is not null; current = current.DeclaringType)
        {
            var ns = current.Namespace?.String;
            if (!string.IsNullOrEmpty(ns) && namespaces.Any(pattern => WildcardMatcher.IsMatch(ns, pattern)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="member"/> must keep its name for engine/framework
    /// binding under <paramref name="profile"/> (rename-only preservation inside symbol renaming).
    /// Lifecycle method names are preserved only on types inheriting Unity/Blazor base types, implementing
    /// engine event/component interfaces, or carrying Blazor <c>[Route]</c>.
    /// </summary>
    public static bool ShouldPreserveMemberNameForProfile(IMemberDef? member, RuntimeProfile profile)
    {
        if (member is null)
            return false;

        switch (profile)
        {
            case RuntimeProfile.UnityIl2Cpp:
                if (HasAnyMatchingAttribute(member, UnityAttributes))
                    return true;
                return member is MethodDef unityMethod &&
                       UnityLifecycleMethodSet.Contains(unityMethod.Name?.String ?? string.Empty) &&
                       IsUnityLifecycleType(unityMethod.DeclaringType);

            case RuntimeProfile.BlazorWasm:
                if (HasAnyMatchingAttribute(member, BlazorAttributes))
                    return true;
                return member is MethodDef blazorMethod &&
                       BlazorLifecycleMethodSet.Contains(blazorMethod.Name?.String ?? string.Empty) &&
                       IsBlazorComponentType(blazorMethod.DeclaringType);

            default:
                return false;
        }
    }

    private static bool HasAnyMatchingAttribute(IHasCustomAttribute provider, IReadOnlyList<string> patterns)
    {
        if (!provider.HasCustomAttributes)
            return false;

        foreach (var attr in provider.CustomAttributes)
        {
            var fullName = attr.TypeFullName;
            foreach (var pattern in patterns)
            {
                if (ObfuscatorHelpers.MatchesAttribute(fullName, pattern))
                    return true;
            }
        }

        return false;
    }

    private static bool IsUnityLifecycleType(TypeDef? type)
    {
        if (type is null)
            return false;

        var visited = new HashSet<TypeDef>();
        ITypeDefOrRef? current = type;
        while (current is not null)
        {
            var unwrapped = UnwrapTypeDefOrRef(current);
            if (unwrapped is null)
                break;

            if (UnityBaseTypeNames.Contains(unwrapped.FullName))
                return true;

            var resolved = unwrapped.ResolveTypeDef();
            if (resolved is null || !visited.Add(resolved))
                break;

            if (ImplementsMatchingInterface(resolved, IsUnityEventInterfaceName))
                return true;

            current = resolved.BaseType;
        }

        return false;
    }

    private static bool IsBlazorComponentType(TypeDef? type)
    {
        if (type is null)
            return false;

        var visited = new HashSet<TypeDef>();
        ITypeDefOrRef? current = type;
        while (current is not null)
        {
            var unwrapped = UnwrapTypeDefOrRef(current);
            if (unwrapped is null)
                break;

            if (BlazorBaseTypeNames.Contains(unwrapped.FullName))
                return true;

            var resolved = unwrapped.ResolveTypeDef();
            if (resolved is null || !visited.Add(resolved))
                break;

            if (HasRouteAttribute(resolved) ||
                ImplementsMatchingInterface(resolved, static fullName => string.Equals(fullName, BlazorComponentInterface, StringComparison.Ordinal)))
            {
                return true;
            }

            current = resolved.BaseType;
        }

        return false;
    }

    private static bool HasRouteAttribute(TypeDef type)
    {
        if (!type.HasCustomAttributes)
            return false;

        foreach (var attr in type.CustomAttributes)
        {
            if (ObfuscatorHelpers.MatchesAttribute(attr.TypeFullName, BlazorRouteAttribute))
                return true;
        }

        return false;
    }

    private static bool IsUnityEventInterfaceName(string fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return false;
        if (string.Equals(fullName, "UnityEngine.EventSystems.IEventSystemHandler", StringComparison.Ordinal))
            return true;
        var lastDot = fullName.LastIndexOf('.');
        if (lastDot <= 0 || lastDot >= fullName.Length - 1)
            return false;
        var ns = fullName[..lastDot];
        var name = fullName[(lastDot + 1)..];
        return (string.Equals(ns, "UnityEngine.EventSystems", StringComparison.Ordinal) ||
                ns.StartsWith("UnityEngine.", StringComparison.Ordinal)) &&
               name.EndsWith("Handler", StringComparison.Ordinal);
    }

    private static bool ImplementsMatchingInterface(TypeDef type, Func<string, bool> predicate)
    {
        if (type.Interfaces.Count == 0)
            return false;

        var queue = new Queue<ITypeDefOrRef>();
        foreach (var iface in type.Interfaces)
        {
            if (iface.Interface is not null)
                queue.Enqueue(iface.Interface);
        }

        var visited = new HashSet<TypeDef>();
        while (queue.Count > 0)
        {
            var unwrapped = UnwrapTypeDefOrRef(queue.Dequeue());
            if (unwrapped is null)
                continue;

            if (predicate(unwrapped.FullName))
                return true;

            var resolved = unwrapped.ResolveTypeDef();
            if (resolved is null || !visited.Add(resolved))
                continue;

            foreach (var baseIface in resolved.Interfaces)
            {
                if (baseIface.Interface is not null)
                    queue.Enqueue(baseIface.Interface);
            }
        }

        return false;
    }

    private static ITypeDefOrRef? UnwrapTypeDefOrRef(ITypeDefOrRef typeRef) =>
        typeRef switch
        {
            TypeSpec { TypeSig: GenericInstSig { GenericType: { } generic } } => generic.TypeDefOrRef,
            TypeSpec { TypeSig: ClassOrValueTypeSig plain } => plain.TypeDefOrRef,
            _ => typeRef
        };

    private static void MergeUniqueIgnoreCase(List<string> target, IReadOnlyList<string> additions)
    {
        var seen = new HashSet<string>(target, StringComparer.OrdinalIgnoreCase);
        foreach (var item in additions)
        {
            if (seen.Add(item))
                target.Add(item);
        }
    }
}
