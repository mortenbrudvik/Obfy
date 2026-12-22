using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Obfy.Core.Utilities;

/// <summary>
/// Kinds of XAML-related IL <c>ldstr</c> sites synchronized with renamed properties and events.
/// </summary>
public enum XamlIlStringKind
{
    DependencyProperty,
    RoutedEvent,
    PropertyChanged,
    PropertyChanging,
    CallerMemberName
}

/// <summary>
/// Describes a single IL <c>ldstr</c> instruction that supplies a property or event name to a
/// WPF/INotifyPropertyChanged API.
/// </summary>
public sealed record XamlIlStringSite(
    MethodDef Method,
    Instruction Instruction,
    XamlIlStringKind Kind,
    TypeDef? OwnerType,
    string OwnerAssemblySimpleName,
    string OwnerFullName,
    string OriginalName,
    bool IsAttached = false);

/// <summary>
/// Attached dependency-property and routed-event accessor methods and static registration fields
/// that have no CLR <see cref="PropertyDef"/> or <see cref="EventDef"/> and must therefore keep
/// their member names cohesive while their declaring type and namespace may still be renamed.
/// </summary>
public sealed class AttachedMemberPreservations
{
    public HashSet<MethodDef> Methods { get; } = [];
    public HashSet<FieldDef> Fields { get; } = [];

    public bool Contains(MethodDef method) => Methods.Contains(method);
    public bool Contains(FieldDef field) => Fields.Contains(field);
}

/// <summary>
/// Tracks and rewrites IL <c>ldstr</c> operands for <c>DependencyProperty.Register*</c>,
/// <c>EventManager.RegisterRoutedEvent</c>, <c>PropertyChangedEventArgs</c> /
/// <c>PropertyChangingEventArgs</c>, and <c>[CallerMemberName]</c> call sites, and collects
/// statically assigned code-behind <c>DataContext</c> types.
/// </summary>
public static class XamlIlStringSync
{
    private const string DependencyPropertyTypeName = "System.Windows.DependencyProperty";
    private const string EventManagerTypeName = "System.Windows.EventManager";
    private const string PropertyChangedEventArgsTypeName = "System.ComponentModel.PropertyChangedEventArgs";
    private const string PropertyChangingEventArgsTypeName = "System.ComponentModel.PropertyChangingEventArgs";
    private const string CallerMemberNameAttributeFullName = "System.Runtime.CompilerServices.CallerMemberNameAttribute";

    private static readonly HashSet<string> DependencyPropertyRegisterMethods = new(StringComparer.Ordinal)
    {
        "Register",
        "RegisterReadOnly",
        "RegisterAttached",
        "RegisterAttachedReadOnly"
    };

    private static readonly HashSet<string> AttachedDependencyPropertyRegisterMethods = new(StringComparer.Ordinal)
    {
        "RegisterAttached",
        "RegisterAttachedReadOnly"
    };

    /// <summary>
    /// Collects accessor methods (<c>GetX</c>/<c>SetX</c>, <c>AddXHandler</c>/<c>RemoveXHandler</c>)
    /// and static identifier fields (<c>XProperty</c>/<c>XPropertyKey</c>, <c>XEvent</c>) for WPF
    /// attached dependency properties and routed events that lack a matching CLR
    /// <see cref="PropertyDef"/> or <see cref="EventDef"/>.
    /// </summary>
    public static AttachedMemberPreservations CollectAttachedMemberPreservations(ModuleDef module)
    {
        ArgumentNullException.ThrowIfNull(module);
        return CollectAttachedMemberPreservations([module]);
    }

    /// <summary>
    /// Collects attached dependency-property and routed-event member preservations across all
    /// modules in a closed set.
    /// </summary>
    public static AttachedMemberPreservations CollectAttachedMemberPreservations(IEnumerable<ModuleDef> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        var preserved = new AttachedMemberPreservations();

        foreach (var module in modules)
        {
            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody || method.Body.Instructions.Count == 0)
                        continue;

                    foreach (var site in ScanMethodStringSites(method, originalTypeFullNames: null, originalPropertyNames: null))
                    {
                        if (site.OwnerType is not { } owner || string.IsNullOrEmpty(site.OriginalName))
                            continue;

                        if (site.Kind == XamlIlStringKind.DependencyProperty && site.IsAttached && !HasProperty(owner, site.OriginalName))
                        {
                            PreserveFieldByName(owner, $"{site.OriginalName}Property", preserved.Fields);
                            PreserveFieldByName(owner, $"{site.OriginalName}PropertyKey", preserved.Fields);
                            PreserveMethodByName(owner, $"Get{site.OriginalName}", preserved.Methods);
                            PreserveMethodByName(owner, $"Set{site.OriginalName}", preserved.Methods);
                        }
                        else if (site.Kind == XamlIlStringKind.RoutedEvent && !HasEvent(owner, site.OriginalName))
                        {
                            PreserveFieldByName(owner, $"{site.OriginalName}Event", preserved.Fields);
                            PreserveMethodByName(owner, $"Add{site.OriginalName}Handler", preserved.Methods);
                            PreserveMethodByName(owner, $"Remove{site.OriginalName}Handler", preserved.Methods);
                        }
                    }
                }
            }
        }

        return preserved;
    }

    private static bool HasProperty(TypeDef owner, string name)
    {
        foreach (var prop in owner.Properties)
        {
            if (string.Equals(prop.Name?.String, name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool HasEvent(TypeDef owner, string name)
    {
        foreach (var evt in owner.Events)
        {
            if (string.Equals(evt.Name?.String, name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static void PreserveFieldByName(TypeDef owner, string name, HashSet<FieldDef> target)
    {
        foreach (var field in owner.Fields)
        {
            if (string.Equals(field.Name?.String, name, StringComparison.Ordinal))
                target.Add(field);
        }
    }

    private static void PreserveMethodByName(TypeDef owner, string name, HashSet<MethodDef> target)
    {
        foreach (var method in owner.Methods)
        {
            if (string.Equals(method.Name?.String, name, StringComparison.Ordinal))
                target.Add(method);
        }
    }

    /// <summary>
    /// Collects all <c>(MethodDef, Instruction)</c> <c>ldstr</c> sites that directly supply
    /// property or event names to WPF registration, change-notification, or
    /// <c>[CallerMemberName]</c> APIs.
    /// </summary>
    public static HashSet<(MethodDef Method, Instruction Instruction)> CollectProtectedStringInstructions(ModuleDef module)
    {
        ArgumentNullException.ThrowIfNull(module);

        var protectedSites = new HashSet<(MethodDef Method, Instruction Instruction)>();
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0)
                    continue;

                foreach (var site in ScanMethodStringSites(method, originalTypeFullNames: null, originalPropertyNames: null))
                    protectedSites.Add((site.Method, site.Instruction));
            }
        }

        return protectedSites;
    }

    /// <summary>
    /// Scans <c>IComponentConnector</c>, <c>IStyleConnector</c>, and any additional
    /// <paramref name="extraXClassTypes"/> for <c>newobj &lt;InSetType&gt;..ctor</c> feeding
    /// <c>set_DataContext</c> (directly or through a local variable), returning
    /// <c>xClassFullName -&gt; set of DataContext VM full names</c> (using <c>+</c> for nested types).
    /// </summary>
    public static Dictionary<string, HashSet<string>> CollectCodeBehindDataContexts(
        ModuleDef module,
        ISet<string>? extraXClassTypes = null)
    {
        ArgumentNullException.ThrowIfNull(module);

        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var connectorTypes = XamlAssemblyInspector.CollectConnectorTypes(module);

        foreach (var type in module.GetTypes())
        {
            var runtimeName = XamlRenameMap.NormalizeRuntimeFullName(type.FullName);
            var dotName = type.FullName.Replace('/', '.');
            if (!connectorTypes.Contains(dotName) &&
                (extraXClassTypes is null || (!extraXClassTypes.Contains(runtimeName) && !extraXClassTypes.Contains(dotName))))
            {
                continue;
            }

            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0)
                    continue;

                CollectMethodDataContexts(module, method, runtimeName, result);
            }
        }

        return result;
    }

    /// <summary>
    /// Rewrites matching <c>ldstr</c> operands in <paramref name="module"/> using
    /// <paramref name="map"/>. Pass <paramref name="originalTypeFullNames"/> and
    /// <paramref name="originalPropertyNames"/> when running after symbol renaming so owner types
    /// and property accessor names still resolve to their original keys.
    /// </summary>
    public static int RewriteIlPropertyAndEventStrings(
        ModuleDef module,
        XamlRenameMap map,
        IReadOnlyDictionary<TypeDef, string>? originalTypeFullNames = null,
        IReadOnlyDictionary<PropertyDef, string>? originalPropertyNames = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(map);

        var rewritten = 0;
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0)
                    continue;

                foreach (var site in ScanMethodStringSites(method, originalTypeFullNames, originalPropertyNames))
                {
                    string? newName = site.Kind switch
                    {
                        XamlIlStringKind.RoutedEvent =>
                            map.TryResolveEvent(site.OwnerAssemblySimpleName, site.OwnerFullName, site.OriginalName, out var ev)
                                ? ev
                                : null,
                        _ =>
                            map.TryResolveProperty(site.OwnerAssemblySimpleName, site.OwnerFullName, site.OriginalName, out var prop)
                                ? prop
                                : null
                    };

                    if (newName is null || string.Equals(newName, site.OriginalName, StringComparison.Ordinal))
                        continue;

                    site.Instruction.Operand = newName;
                    rewritten++;
                }
            }
        }

        return rewritten;
    }

    private static List<XamlIlStringSite> ScanMethodStringSites(
        MethodDef method,
        IReadOnlyDictionary<TypeDef, string>? originalTypeFullNames,
        IReadOnlyDictionary<PropertyDef, string>? originalPropertyNames)
    {
        var body = method.Body;
        var branchTargets = CollectBranchTargets(body);
        var localStrings = new Dictionary<int, HashSet<Instruction>>();
        var declaringType = method.DeclaringType;
        var propertyAccessorName = TryGetOwningPropertyName(method, originalPropertyNames);
        var declaringProperties = CollectHierarchyPropertyNames(declaringType, originalPropertyNames);
        var implementsNotify = ImplementsNotifyPropertyInterface(declaringType);

        // Fixed-point pass collects stloc definitions across all blocks so ControlFlow-shuffled
        // basic blocks still propagate ldstr origins to downstream ldloc uses.
        const int maxPasses = 8;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            var stack = new List<StackSlot>();
            var changed = false;

            foreach (var insn in body.Instructions)
            {
                if (branchTargets.Contains(insn))
                    stack.Clear();

                var op = insn.OpCode;

                if (op.Code == Code.Ldstr && insn.Operand is string)
                {
                    stack.Add(new StackSlot(LdstrInsns: [insn]));
                    continue;
                }

                if (op.Code == Code.Ldtoken && insn.Operand is ITypeDefOrRef tokenType)
                {
                    stack.Add(new StackSlot(TypeToken: tokenType));
                    continue;
                }

                if (op.Code == Code.Dup)
                {
                    stack.Add(stack.Count > 0 ? stack[^1] : default);
                    continue;
                }

                if (TryGetStoreLocalIndex(insn, body, out var stLocIdx))
                {
                    var popped = PopOne(stack);
                    if (popped.LdstrInsns is { Length: > 0 })
                    {
                        if (!localStrings.TryGetValue(stLocIdx, out var set))
                        {
                            set = [];
                            localStrings[stLocIdx] = set;
                        }

                        foreach (var src in popped.LdstrInsns)
                        {
                            if (set.Add(src))
                                changed = true;
                        }
                    }

                    continue;
                }

                if (TryGetLoadLocalIndex(insn, body, out var ldLocIdx))
                {
                    localStrings.TryGetValue(ldLocIdx, out var storedSet);
                    stack.Add(new StackSlot(LdstrInsns: storedSet is { Count: > 0 } ? [.. storedSet] : null));
                    continue;
                }

                if (op.Code is Code.Call or Code.Callvirt or Code.Newobj && insn.Operand is IMethod callee)
                {
                    insn.CalculateStackUsage(out var pushes, out var pops);
                    var args = PopMany(stack, pops);

                    if (op.Code == Code.Call &&
                        string.Equals(callee.Name?.String, "GetTypeFromHandle", StringComparison.Ordinal) &&
                        string.Equals(callee.DeclaringType?.FullName, "System.Type", StringComparison.Ordinal) &&
                        args.Length >= 1 &&
                        args[0].TypeToken is not null)
                    {
                        stack.Add(new StackSlot(TypeToken: args[0].TypeToken));
                        continue;
                    }

                    for (var p = 0; p < pushes; p++)
                        stack.Add(default);
                    continue;
                }

                if (op.Code is Code.Castclass or Code.Isinst or Code.Box)
                {
                    var top = PopOne(stack);
                    stack.Add(top);
                    continue;
                }

                insn.CalculateStackUsage(out var defaultPushes, out var defaultPops);
                if (defaultPops > 0)
                    PopMany(stack, defaultPops);
                for (var p = 0; p < defaultPushes; p++)
                    stack.Add(default);
            }

            if (!changed)
                break;
        }

        // Final classification pass using converged local definitions.
        var sites = new List<XamlIlStringSite>();
        var seenSites = new HashSet<(Instruction, XamlIlStringKind)>();
        var finalStack = new List<StackSlot>();

        foreach (var insn in body.Instructions)
        {
            if (branchTargets.Contains(insn))
                finalStack.Clear();

            var op = insn.OpCode;

            if (op.Code == Code.Ldstr && insn.Operand is string)
            {
                finalStack.Add(new StackSlot(LdstrInsns: [insn]));
                continue;
            }

            if (op.Code == Code.Ldtoken && insn.Operand is ITypeDefOrRef tokenType)
            {
                finalStack.Add(new StackSlot(TypeToken: tokenType));
                continue;
            }

            if (op.Code == Code.Dup)
            {
                finalStack.Add(finalStack.Count > 0 ? finalStack[^1] : default);
                continue;
            }

            if (TryGetStoreLocalIndex(insn, body, out _))
            {
                PopOne(finalStack);
                continue;
            }

            if (TryGetLoadLocalIndex(insn, body, out var ldLocIdx))
            {
                localStrings.TryGetValue(ldLocIdx, out var storedSet);
                finalStack.Add(new StackSlot(LdstrInsns: storedSet is { Count: > 0 } ? [.. storedSet] : null));
                continue;
            }

            if (op.Code is Code.Call or Code.Callvirt or Code.Newobj && insn.Operand is IMethod callee)
            {
                insn.CalculateStackUsage(out var pushes, out var pops);
                var args = PopMany(finalStack, pops);

                if (op.Code == Code.Call &&
                    string.Equals(callee.Name?.String, "GetTypeFromHandle", StringComparison.Ordinal) &&
                    string.Equals(callee.DeclaringType?.FullName, "System.Type", StringComparison.Ordinal) &&
                    args.Length >= 1 &&
                    args[0].TypeToken is not null)
                {
                    finalStack.Add(new StackSlot(TypeToken: args[0].TypeToken));
                    continue;
                }

                ClassifyCallSite(
                    method, declaringType, propertyAccessorName, declaringProperties, implementsNotify,
                    op.Code, callee, args, originalTypeFullNames, sites, seenSites);

                for (var p = 0; p < pushes; p++)
                    finalStack.Add(default);
                continue;
            }

            if (op.Code is Code.Castclass or Code.Isinst or Code.Box)
            {
                var top = PopOne(finalStack);
                finalStack.Add(top);
                continue;
            }

            insn.CalculateStackUsage(out var defaultPushes, out var defaultPops);
            if (defaultPops > 0)
                PopMany(finalStack, defaultPops);
            for (var p = 0; p < defaultPushes; p++)
                finalStack.Add(default);
        }

        return sites;
    }

    private static void ClassifyCallSite(
        MethodDef callerMethod,
        TypeDef declaringType,
        string? propertyAccessorName,
        HashSet<string> declaringProperties,
        bool implementsNotify,
        Code opCode,
        IMethod callee,
        StackSlot[] args,
        IReadOnlyDictionary<TypeDef, string>? originalTypeFullNames,
        List<XamlIlStringSite> sites,
        HashSet<(Instruction, XamlIlStringKind)> seenSites)
    {
        var unwrapped = callee is MethodSpec spec ? spec.Method : callee;
        var calleeDeclFullName = unwrapped.DeclaringType?.FullName;
        var calleeName = unwrapped.Name?.String;
        var sig = unwrapped.MethodSig;
        if (sig is null)
            return;

        var argOffset = opCode != Code.Newobj && sig.HasThis ? 1 : 0;

        // DependencyProperty.Register*(string name, Type propertyType, Type ownerType, ...)
        if (opCode == Code.Call &&
            string.Equals(calleeDeclFullName, DependencyPropertyTypeName, StringComparison.Ordinal) &&
            calleeName is not null &&
            DependencyPropertyRegisterMethods.Contains(calleeName) &&
            sig.Params.Count >= 3 &&
            IsStringType(sig.Params[0]) &&
            args.Length > argOffset &&
            args[argOffset].LdstrInsns is { Length: > 0 } dpInsns)
        {
            var isAttached = AttachedDependencyPropertyRegisterMethods.Contains(calleeName);
            var ownerToken = args.Length > argOffset + 2 ? args[argOffset + 2].TypeToken : null;
            var owner = ResolveOwnerInfo(declaringType, ownerToken, originalTypeFullNames);
            foreach (var dpLdstr in dpInsns)
            {
                if (dpLdstr.Operand is string dpName && seenSites.Add((dpLdstr, XamlIlStringKind.DependencyProperty)))
                {
                    sites.Add(new XamlIlStringSite(
                        callerMethod, dpLdstr, XamlIlStringKind.DependencyProperty,
                        owner.TypeDef, owner.AssemblyName, owner.FullName, dpName, isAttached));
                }
            }
            return;
        }

        // EventManager.RegisterRoutedEvent(string name, RoutingStrategy strategy, Type handlerType, Type ownerType)
        if (opCode == Code.Call &&
            string.Equals(calleeDeclFullName, EventManagerTypeName, StringComparison.Ordinal) &&
            string.Equals(calleeName, "RegisterRoutedEvent", StringComparison.Ordinal) &&
            sig.Params.Count >= 4 &&
            IsStringType(sig.Params[0]) &&
            args.Length > argOffset &&
            args[argOffset].LdstrInsns is { Length: > 0 } evInsns)
        {
            var ownerToken = args.Length > argOffset + 3 ? args[argOffset + 3].TypeToken : null;
            var owner = ResolveOwnerInfo(declaringType, ownerToken, originalTypeFullNames);
            foreach (var evLdstr in evInsns)
            {
                if (evLdstr.Operand is string evName && seenSites.Add((evLdstr, XamlIlStringKind.RoutedEvent)))
                {
                    sites.Add(new XamlIlStringSite(
                        callerMethod, evLdstr, XamlIlStringKind.RoutedEvent,
                        owner.TypeDef, owner.AssemblyName, owner.FullName, evName));
                }
            }
            return;
        }

        // new PropertyChangedEventArgs(string) / new PropertyChangingEventArgs(string)
        if (opCode == Code.Newobj &&
            string.Equals(calleeName, ".ctor", StringComparison.Ordinal) &&
            sig.Params.Count == 1 &&
            IsStringType(sig.Params[0]) &&
            args.Length > 0 &&
            args[0].LdstrInsns is { Length: > 0 } notifyInsns)
        {
            if (string.Equals(calleeDeclFullName, PropertyChangedEventArgsTypeName, StringComparison.Ordinal))
            {
                var owner = ResolveOwnerInfo(declaringType, ownerToken: null, originalTypeFullNames);
                foreach (var notifyLdstr in notifyInsns)
                {
                    if (notifyLdstr.Operand is string notifyName &&
                        !string.IsNullOrEmpty(notifyName) &&
                        seenSites.Add((notifyLdstr, XamlIlStringKind.PropertyChanged)))
                    {
                        sites.Add(new XamlIlStringSite(
                            callerMethod, notifyLdstr, XamlIlStringKind.PropertyChanged,
                            owner.TypeDef, owner.AssemblyName, owner.FullName, notifyName));
                    }
                }
                return;
            }

            if (string.Equals(calleeDeclFullName, PropertyChangingEventArgsTypeName, StringComparison.Ordinal))
            {
                var owner = ResolveOwnerInfo(declaringType, ownerToken: null, originalTypeFullNames);
                foreach (var notifyLdstr in notifyInsns)
                {
                    if (notifyLdstr.Operand is string notifyName &&
                        !string.IsNullOrEmpty(notifyName) &&
                        seenSites.Add((notifyLdstr, XamlIlStringKind.PropertyChanging)))
                    {
                        sites.Add(new XamlIlStringSite(
                            callerMethod, notifyLdstr, XamlIlStringKind.PropertyChanging,
                            owner.TypeDef, owner.AssemblyName, owner.FullName, notifyName));
                    }
                }
                return;
            }
        }

        // [CallerMemberName] arguments matching either the enclosing property accessor or (when the
        // declaring type implements INotifyPropertyChanged/Changing or calls a helper on itself or
        // its base hierarchy) any property declared on declaringType or its base types.
        MethodDef? calleeDef = unwrapped as MethodDef;
        if (calleeDef is null && unwrapped is MemberRef mr)
            calleeDef = mr.ResolveMethod();

        if (calleeDef is null || calleeDef.ParamDefs.Count == 0)
            return;

        var allowAnyDeclaringProperty =
            declaringProperties.Count > 0 &&
            (implementsNotify || IsDeclaredOnTypeOrBase(declaringType, calleeDef.DeclaringType));

        if (propertyAccessorName is null && !allowAnyDeclaringProperty)
            return;

        foreach (var paramDef in calleeDef.ParamDefs)
        {
            var seq = paramDef.Sequence;
            if (seq < 1)
                continue;

            if (!HasCallerMemberNameAttribute(paramDef))
                continue;

            var paramIndex = seq - 1;
            var stackIndex = argOffset + paramIndex;
            if (stackIndex >= args.Length || args[stackIndex].LdstrInsns is not { Length: > 0 } callerInsns)
                continue;

            foreach (var callerLdstr in callerInsns)
            {
                if (callerLdstr.Operand is not string callerName || string.IsNullOrEmpty(callerName))
                    continue;

                var matchesAccessor = propertyAccessorName is not null &&
                                      string.Equals(callerName, propertyAccessorName, StringComparison.Ordinal);
                var matchesHierarchyProp = allowAnyDeclaringProperty && declaringProperties.Contains(callerName);

                if ((matchesAccessor || matchesHierarchyProp) &&
                    seenSites.Add((callerLdstr, XamlIlStringKind.CallerMemberName)))
                {
                    var owner = ResolveOwnerInfo(declaringType, ownerToken: null, originalTypeFullNames);
                    sites.Add(new XamlIlStringSite(
                        callerMethod, callerLdstr, XamlIlStringKind.CallerMemberName,
                        owner.TypeDef, owner.AssemblyName, owner.FullName, callerName));
                }
            }
        }
    }

    private static void CollectMethodDataContexts(
        ModuleDef module,
        MethodDef method,
        string xClassFullName,
        Dictionary<string, HashSet<string>> result)
    {
        var body = method.Body;
        var branchTargets = CollectBranchTargets(body);
        var localTypes = new Dictionary<int, HashSet<TypeDef>>();

        // Fixed-point scan handles ControlFlow-shuffled basic blocks where ldloc/set_DataContext
        // can appear before newobj/stloc in physical instruction order.
        const int maxPasses = 8;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            var stack = new List<DataContextSlot>();
            var changed = false;

            foreach (var insn in body.Instructions)
            {
                if (branchTargets.Contains(insn))
                    stack.Clear();

                var op = insn.OpCode;

                if (op.Code == Code.Dup)
                {
                    stack.Add(stack.Count > 0 ? stack[^1] : default);
                    continue;
                }

                if (TryGetStoreLocalIndex(insn, body, out var stLocIdx))
                {
                    var popped = PopOne(stack);
                    if (popped.Types is { Count: > 0 })
                    {
                        if (!localTypes.TryGetValue(stLocIdx, out var set))
                        {
                            set = [];
                            localTypes[stLocIdx] = set;
                        }

                        foreach (var t in popped.Types)
                        {
                            if (set.Add(t))
                                changed = true;
                        }
                    }

                    continue;
                }

                if (TryGetLoadLocalIndex(insn, body, out var ldLocIdx))
                {
                    localTypes.TryGetValue(ldLocIdx, out var set);
                    stack.Add(new DataContextSlot(set is { Count: > 0 } ? new List<TypeDef>(set) : null));
                    continue;
                }

                if (op.Code is Code.Call or Code.Callvirt or Code.Newobj && insn.Operand is IMethod callee)
                {
                    insn.CalculateStackUsage(out var pushes, out var pops);
                    var args = PopMany(stack, pops);

                    if (op.Code == Code.Newobj)
                    {
                        var constructed = ResolveInModuleType(module, callee.DeclaringType);
                        stack.Add(new DataContextSlot(constructed is not null ? [constructed] : null));
                        continue;
                    }

                    if (string.Equals(callee.Name?.String, "set_DataContext", StringComparison.Ordinal) &&
                        callee.MethodSig is { Params.Count: 1 })
                    {
                        var argIndex = callee.MethodSig.HasThis ? 1 : 0;
                        if (args.Length > argIndex && args[argIndex].Types is { Count: > 0 } vmTypes)
                        {
                            if (!result.TryGetValue(xClassFullName, out var vmSet))
                            {
                                vmSet = new HashSet<string>(StringComparer.Ordinal);
                                result[xClassFullName] = vmSet;
                            }

                            foreach (var vmType in vmTypes)
                                vmSet.Add(XamlRenameMap.NormalizeRuntimeFullName(vmType.FullName));
                        }
                    }

                    for (var p = 0; p < pushes; p++)
                        stack.Add(default);
                    continue;
                }

                if (op.Code is Code.Castclass or Code.Isinst or Code.Box)
                {
                    var top = PopOne(stack);
                    stack.Add(top);
                    continue;
                }

                insn.CalculateStackUsage(out var defaultPushes, out var defaultPops);
                if (defaultPops > 0)
                    PopMany(stack, defaultPops);
                for (var p = 0; p < defaultPushes; p++)
                    stack.Add(default);
            }

            if (!changed)
                break;
        }
    }

    private static HashSet<string> CollectHierarchyPropertyNames(
        TypeDef declaringType,
        IReadOnlyDictionary<PropertyDef, string>? originalPropertyNames)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<TypeDef>();
        for (var cur = declaringType; cur is not null && visited.Add(cur); cur = cur.BaseType?.ResolveTypeDef())
        {
            foreach (var prop in cur.Properties)
            {
                var origName = originalPropertyNames is not null && originalPropertyNames.TryGetValue(prop, out var orig)
                    ? orig
                    : prop.Name?.String;
                if (!string.IsNullOrEmpty(origName))
                    names.Add(origName);
            }
        }

        return names;
    }

    private static bool ImplementsNotifyPropertyInterface(TypeDef declaringType)
    {
        var visited = new HashSet<TypeDef>();
        var stack = new Stack<ITypeDefOrRef>();
        for (var cur = declaringType; cur is not null && visited.Add(cur); cur = cur.BaseType?.ResolveTypeDef())
        {
            foreach (var iface in cur.Interfaces)
            {
                if (iface.Interface is not null)
                    stack.Push(iface.Interface);
            }
        }

        var visitedIfaces = new HashSet<string>(StringComparer.Ordinal);
        while (stack.Count > 0)
        {
            var ifaceRef = stack.Pop();
            var fullName = ifaceRef.FullName;
            if (!visitedIfaces.Add(fullName))
                continue;

            if (string.Equals(fullName, "System.ComponentModel.INotifyPropertyChanged", StringComparison.Ordinal) ||
                string.Equals(fullName, "System.ComponentModel.INotifyPropertyChanging", StringComparison.Ordinal))
            {
                return true;
            }

            var resolved = ifaceRef.ResolveTypeDef();
            if (resolved is null)
                continue;

            foreach (var baseIface in resolved.Interfaces)
            {
                if (baseIface.Interface is not null)
                    stack.Push(baseIface.Interface);
            }
        }

        return false;
    }

    private static bool IsDeclaredOnTypeOrBase(TypeDef declaringType, TypeDef? calleeDeclaringType)
    {
        if (calleeDeclaringType is null)
            return false;

        var visited = new HashSet<TypeDef>();
        for (var cur = declaringType; cur is not null && visited.Add(cur); cur = cur.BaseType?.ResolveTypeDef())
        {
            if (ReferenceEquals(cur, calleeDeclaringType) ||
                (string.Equals(cur.FullName, calleeDeclaringType.FullName, StringComparison.Ordinal) &&
                 string.Equals(cur.Module?.Assembly?.Name?.String, calleeDeclaringType.Module?.Assembly?.Name?.String, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static TypeDef? ResolveInModuleType(ModuleDef module, ITypeDefOrRef? typeRef)
    {
        if (typeRef is TypeDef td && td.Module == module)
            return td;

        var resolved = typeRef?.ResolveTypeDef();
        return resolved is not null && resolved.Module == module ? resolved : null;
    }

    private static (TypeDef? TypeDef, string AssemblyName, string FullName) ResolveOwnerInfo(
        TypeDef declaringType,
        ITypeDefOrRef? ownerToken,
        IReadOnlyDictionary<TypeDef, string>? originalTypeFullNames)
    {
        TypeDef? ownerDef = ownerToken as TypeDef ?? ownerToken?.ResolveTypeDef();
        if (ownerDef is null)
            ownerDef = declaringType;

        var asmName = ownerDef.Module?.Assembly?.Name?.String ?? declaringType.Module?.Assembly?.Name?.String ?? string.Empty;
        var fullName = originalTypeFullNames is not null && originalTypeFullNames.TryGetValue(ownerDef, out var orig)
            ? XamlRenameMap.NormalizeRuntimeFullName(orig)
            : XamlRenameMap.NormalizeRuntimeFullName(ownerDef.FullName);

        return (ownerDef, asmName, fullName);
    }

    private static string? TryGetOwningPropertyName(
        MethodDef method,
        IReadOnlyDictionary<PropertyDef, string>? originalPropertyNames)
    {
        var declaringType = method.DeclaringType;
        if (declaringType is not null)
        {
            foreach (var prop in declaringType.Properties)
            {
                if (prop.GetMethod == method || prop.SetMethod == method)
                {
                    return originalPropertyNames is not null && originalPropertyNames.TryGetValue(prop, out var orig)
                        ? orig
                        : prop.Name?.String;
                }
            }
        }

        var name = method.Name?.String;
        if (name is not null && (name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal)) && name.Length > 4)
            return name[4..];

        return null;
    }

    private static bool HasCallerMemberNameAttribute(ParamDef paramDef)
    {
        foreach (var attr in paramDef.CustomAttributes)
        {
            if (string.Equals(attr.TypeFullName, CallerMemberNameAttributeFullName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool IsStringType(TypeSig sig) => sig.ElementType == ElementType.String;

    private static HashSet<Instruction> CollectBranchTargets(CilBody body)
    {
        var targets = new HashSet<Instruction>();
        foreach (var insn in body.Instructions)
        {
            if (insn.Operand is Instruction target)
                targets.Add(target);
            else if (insn.Operand is Instruction[] switchTargets)
            {
                foreach (var t in switchTargets)
                {
                    if (t is not null)
                        targets.Add(t);
                }
            }
        }

        foreach (var eh in body.ExceptionHandlers)
        {
            if (eh.TryStart is not null) targets.Add(eh.TryStart);
            if (eh.HandlerStart is not null) targets.Add(eh.HandlerStart);
            if (eh.FilterStart is not null) targets.Add(eh.FilterStart);
        }

        return targets;
    }

    private static bool TryGetStoreLocalIndex(Instruction insn, CilBody body, out int index)
    {
        switch (insn.OpCode.Code)
        {
            case Code.Stloc_0: index = 0; return true;
            case Code.Stloc_1: index = 1; return true;
            case Code.Stloc_2: index = 2; return true;
            case Code.Stloc_3: index = 3; return true;
            case Code.Stloc:
            case Code.Stloc_S:
                if (insn.Operand is Local local)
                {
                    index = local.Index;
                    return true;
                }
                break;
        }

        index = -1;
        return false;
    }

    private static bool TryGetLoadLocalIndex(Instruction insn, CilBody body, out int index)
    {
        switch (insn.OpCode.Code)
        {
            case Code.Ldloc_0: index = 0; return true;
            case Code.Ldloc_1: index = 1; return true;
            case Code.Ldloc_2: index = 2; return true;
            case Code.Ldloc_3: index = 3; return true;
            case Code.Ldloc:
            case Code.Ldloc_S:
                if (insn.Operand is Local local)
                {
                    index = local.Index;
                    return true;
                }
                break;
        }

        index = -1;
        return false;
    }

    private static T PopOne<T>(List<T> stack) where T : struct
    {
        if (stack.Count == 0)
            return default;

        var idx = stack.Count - 1;
        var val = stack[idx];
        stack.RemoveAt(idx);
        return val;
    }

    private static T[] PopMany<T>(List<T> stack, int count) where T : struct
    {
        if (count <= 0)
            return [];

        var result = new T[count];
        for (var i = count - 1; i >= 0; i--)
        {
            if (stack.Count == 0)
                break;

            var idx = stack.Count - 1;
            result[i] = stack[idx];
            stack.RemoveAt(idx);
        }

        return result;
    }

    private readonly record struct StackSlot(
        Instruction[]? LdstrInsns = null,
        ITypeDefOrRef? TypeToken = null);

    private readonly record struct DataContextSlot(List<TypeDef>? Types = null);
}
