using System.Buffers.Binary;
using System.Resources;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using dnlib.DotNet;

namespace Obfy.Core.Utilities;

/// <summary>
/// Maps original assembly-qualified types, namespaces, properties, events, methods, and fields to
/// their renamed equivalents for XAML/BAML and IL string rewriting, with inheritance-chain and
/// property-type lookup support.
/// </summary>
public sealed class XamlRenameMap
{
    public Dictionary<(string AssemblySimpleName, string OldRuntimeFullName), string> TypeRenames { get; } =
        new(Tuple2OrdinalComparer.Instance);

    public Dictionary<(string AssemblySimpleName, string OldNamespace), string> NamespaceRenames { get; } =
        new(Tuple2OrdinalComparer.Instance);

    public Dictionary<(string AssemblySimpleName, string OldOwnerFullName, string OldPropertyName), string> PropertyRenames { get; } =
        new(Tuple3OrdinalComparer.Instance);

    public Dictionary<(string AssemblySimpleName, string OldOwnerFullName, string OldEventName), string> EventRenames { get; } =
        new(Tuple3OrdinalComparer.Instance);

    public Dictionary<(string AssemblySimpleName, string OldOwnerFullName, string OldMethodName), string> MethodRenames { get; } =
        new(Tuple3OrdinalComparer.Instance);

    public Dictionary<(string AssemblySimpleName, string OldOwnerFullName, string OldFieldName), string> FieldRenames { get; } =
        new(Tuple3OrdinalComparer.Instance);

    public Dictionary<(string AssemblySimpleName, string OldTypeFullName), (string AssemblySimpleName, string OldBaseFullName)> BaseTypeLookup { get; } =
        new(Tuple2OrdinalComparer.Instance);

    public Dictionary<(string AssemblySimpleName, string OldOwnerFullName, string OldPropertyName), (string AssemblySimpleName, string OldPropertyTypeFullName)> PropertyTypeLookup { get; } =
        new(Tuple3OrdinalComparer.Instance);

    public static string GetAssemblySimpleName(string? assemblyFullName)
    {
        if (string.IsNullOrWhiteSpace(assemblyFullName))
            return string.Empty;

        var comma = assemblyFullName.IndexOf(',');
        return (comma >= 0 ? assemblyFullName[..comma] : assemblyFullName).Trim();
    }

    public static string NormalizeRuntimeFullName(string fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return string.Empty;

        return fullName.Trim().Replace('/', '+');
    }

    public bool TryResolveType(
        string assemblySimpleName,
        string oldRuntimeFullName,
        out string newRuntimeFullName) =>
        TryResolveType(assemblySimpleName, currentAssemblySimpleName: assemblySimpleName, oldRuntimeFullName, out newRuntimeFullName);

    public bool TryResolveType(
        string assemblySimpleName,
        string currentAssemblySimpleName,
        string oldRuntimeFullName,
        out string newRuntimeFullName)
    {
        var normalized = NormalizeRuntimeFullName(oldRuntimeFullName);
        if (normalized.Length == 0)
        {
            newRuntimeFullName = string.Empty;
            return false;
        }

        if (!string.IsNullOrEmpty(assemblySimpleName) &&
            TypeRenames.TryGetValue((assemblySimpleName, normalized), out var exact))
        {
            newRuntimeFullName = exact;
            return true;
        }

        if ((string.IsNullOrEmpty(assemblySimpleName) ||
             string.Equals(assemblySimpleName, currentAssemblySimpleName, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrEmpty(currentAssemblySimpleName) &&
            TypeRenames.TryGetValue((currentAssemblySimpleName, normalized), out var local))
        {
            newRuntimeFullName = local;
            return true;
        }

        newRuntimeFullName = string.Empty;
        return false;
    }

    public bool TryResolveNamespace(
        string assemblySimpleName,
        string oldNamespace,
        out string newNamespace)
    {
        if (!string.IsNullOrEmpty(oldNamespace) &&
            NamespaceRenames.TryGetValue((assemblySimpleName, oldNamespace), out var exact))
        {
            newNamespace = exact;
            return true;
        }

        newNamespace = string.Empty;
        return false;
    }

    public bool TryResolveProperty(
        string assemblySimpleName,
        string oldOwnerFullName,
        string oldPropertyName,
        out string newPropertyName) =>
        TryResolveMemberWalkingBases(PropertyRenames, assemblySimpleName, oldOwnerFullName, oldPropertyName, out newPropertyName);

    public bool TryResolveEvent(
        string assemblySimpleName,
        string oldOwnerFullName,
        string oldEventName,
        out string newEventName) =>
        TryResolveMemberWalkingBases(EventRenames, assemblySimpleName, oldOwnerFullName, oldEventName, out newEventName);

    public bool TryResolveMethod(
        string assemblySimpleName,
        string oldOwnerFullName,
        string oldMethodName,
        out string newMethodName) =>
        TryResolveMemberWalkingBases(MethodRenames, assemblySimpleName, oldOwnerFullName, oldMethodName, out newMethodName);

    public bool TryResolveField(
        string assemblySimpleName,
        string oldOwnerFullName,
        string oldFieldName,
        out string newFieldName) =>
        TryResolveMemberWalkingBases(FieldRenames, assemblySimpleName, oldOwnerFullName, oldFieldName, out newFieldName);

    public bool TryResolvePropertyType(
        string assemblySimpleName,
        string oldOwnerFullName,
        string oldPropertyName,
        out (string AssemblySimpleName, string OldPropertyTypeFullName) propertyType)
    {
        var curAsm = assemblySimpleName;
        var curType = NormalizeRuntimeFullName(oldOwnerFullName);
        var visited = new HashSet<(string, string)>(Tuple2OrdinalComparer.Instance);

        while (curType.Length > 0 && visited.Add((curAsm, curType)))
        {
            if (PropertyTypeLookup.TryGetValue((curAsm, curType, oldPropertyName), out propertyType))
                return true;

            if (!BaseTypeLookup.TryGetValue((curAsm, curType), out var next))
                break;

            curAsm = next.AssemblySimpleName;
            curType = NormalizeRuntimeFullName(next.OldBaseFullName);
        }

        propertyType = default;
        return false;
    }

    public bool ContainsKnownType(string assemblySimpleName, string oldRuntimeFullName)
    {
        var normalized = NormalizeRuntimeFullName(oldRuntimeFullName);
        if (normalized.Length == 0)
            return false;

        if (TypeRenames.ContainsKey((assemblySimpleName, normalized)) ||
            BaseTypeLookup.ContainsKey((assemblySimpleName, normalized)))
        {
            return true;
        }

        foreach (var (asm, owner, _) in PropertyRenames.Keys)
        {
            if (string.Equals(asm, assemblySimpleName, StringComparison.Ordinal) &&
                string.Equals(owner, normalized, StringComparison.Ordinal))
                return true;
        }

        foreach (var (asm, owner, _) in EventRenames.Keys)
        {
            if (string.Equals(asm, assemblySimpleName, StringComparison.Ordinal) &&
                string.Equals(owner, normalized, StringComparison.Ordinal))
                return true;
        }

        foreach (var (asm, owner, _) in FieldRenames.Keys)
        {
            if (string.Equals(asm, assemblySimpleName, StringComparison.Ordinal) &&
                string.Equals(owner, normalized, StringComparison.Ordinal))
                return true;
        }

        foreach (var (asm, owner, _) in MethodRenames.Keys)
        {
            if (string.Equals(asm, assemblySimpleName, StringComparison.Ordinal) &&
                string.Equals(owner, normalized, StringComparison.Ordinal))
                return true;
        }

        foreach (var (asm, owner, _) in PropertyTypeLookup.Keys)
        {
            if (string.Equals(asm, assemblySimpleName, StringComparison.Ordinal) &&
                string.Equals(owner, normalized, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private bool TryResolveMemberWalkingBases(
        Dictionary<(string AssemblySimpleName, string OldOwnerFullName, string OldMemberName), string> table,
        string assemblySimpleName,
        string oldOwnerFullName,
        string oldMemberName,
        out string newMemberName)
    {
        var curAsm = assemblySimpleName;
        var curType = NormalizeRuntimeFullName(oldOwnerFullName);
        var visited = new HashSet<(string, string)>(Tuple2OrdinalComparer.Instance);

        while (curType.Length > 0 && visited.Add((curAsm, curType)))
        {
            if (table.TryGetValue((curAsm, curType, oldMemberName), out var renamed))
            {
                newMemberName = renamed;
                return true;
            }

            if (!BaseTypeLookup.TryGetValue((curAsm, curType), out var next))
                break;

            curAsm = next.AssemblySimpleName;
            curType = NormalizeRuntimeFullName(next.OldBaseFullName);
        }

        newMemberName = string.Empty;
        return false;
    }

    private sealed class Tuple2OrdinalComparer : IEqualityComparer<(string, string)>
    {
        public static readonly Tuple2OrdinalComparer Instance = new();
        public bool Equals((string, string) x, (string, string) y) =>
            string.Equals(x.Item1, y.Item1, StringComparison.Ordinal) &&
            string.Equals(x.Item2, y.Item2, StringComparison.Ordinal);
        public int GetHashCode((string, string) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Item1 ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.Item2 ?? string.Empty));
    }

    private sealed class Tuple3OrdinalComparer : IEqualityComparer<(string, string, string)>
    {
        public static readonly Tuple3OrdinalComparer Instance = new();
        public bool Equals((string, string, string) x, (string, string, string) y) =>
            string.Equals(x.Item1, y.Item1, StringComparison.Ordinal) &&
            string.Equals(x.Item2, y.Item2, StringComparison.Ordinal) &&
            string.Equals(x.Item3, y.Item3, StringComparison.Ordinal);
        public int GetHashCode((string, string, string) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Item1 ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.Item2 ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.Item3 ?? string.Empty));
    }
}

/// <summary>
/// Result of pre-scanning BAML and embedded XAML resources before symbol renaming.
/// Distinguishes safely rewritable types and statically resolved binding properties from
/// fail-closed fallback types and unresolved binding path names.
/// </summary>
public sealed class XamlRewritePlan
{
    public HashSet<string> RewritableTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<string> FallbackPreservedTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<string> StaticallyBoundTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<(string OwnerFullName, string PropertyName)> RenamableBindingProperties { get; } = [];
    public HashSet<string> PreservedUnresolvedBindingPaths { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> XClassDataContexts { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = [];

    public static XamlRewritePlan AnalyzeModule(ModuleDef module, ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        return AnalyzeClosedSet([module], warnings);
    }

    public static XamlRewritePlan AnalyzeClosedSet(IEnumerable<ModuleDef> modules, ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(modules);
        var moduleList = modules.ToList();
        var plan = new XamlRewritePlan();

        var typeIndex = ModuleTypeIndex.Build(moduleList);

        foreach (var module in moduleList)
        {
            var extraXClasses = CollectXClasses(module);
            var dataContexts = XamlIlStringSync.CollectCodeBehindDataContexts(module, extraXClasses);
            foreach (var (xClass, vms) in dataContexts)
            {
                if (!plan.XClassDataContexts.TryGetValue(xClass, out var targetSet))
                {
                    targetSet = new HashSet<string>(StringComparer.Ordinal);
                    plan.XClassDataContexts[xClass] = targetSet;
                }

                foreach (var vm in vms)
                    targetSet.Add(vm);
            }
        }

        foreach (var module in moduleList)
        {
            var currentAsm = module.Assembly?.Name?.String ?? string.Empty;
            AnalyzeGResources(module, currentAsm, typeIndex, plan, warnings);
            AnalyzeEmbeddedXamlResources(module, currentAsm, typeIndex, plan, warnings);
            AnalyzeEmbeddedXbfResources(module, currentAsm, typeIndex, plan, warnings);
        }

        return plan;
    }

    private static HashSet<string> CollectXClasses(ModuleDef module)
    {
        var xClasses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in module.Resources)
        {
            if (resource is not EmbeddedResource embedded)
                continue;

            var name = embedded.Name?.String;
            if (string.IsNullOrEmpty(name))
                continue;

            if (name.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var ms = new MemoryStream(embedded.CreateReader().ToArray(), writable: false);
                    using var reader = new ResourceReader(ms);
                    var enumerator = reader.GetEnumerator();
                    while (enumerator.MoveNext())
                    {
                        if (enumerator.Key is not string entryName ||
                            !entryName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        reader.GetResourceData(entryName, out var resType, out var resData);
                        if (!string.Equals(resType, XamlResourceRewriter.StreamResourceType, StringComparison.Ordinal) ||
                            resData is null ||
                            resData.Length < 4)
                        {
                            continue;
                        }

                        var len = BinaryPrimitives.ReadInt32LittleEndian(resData);
                        if (len <= 0 || len > resData.Length - 4)
                            continue;

                        if (!BamlDocument.TryRead(resData.AsSpan(4, len), out var doc, out _) || doc is null)
                            continue;

                        var strings = XamlResourceRewriter.CollectStringTable(doc);
                        var assemblies = XamlResourceRewriter.CollectAssemblyTable(doc);
                        var types = XamlResourceRewriter.CollectTypeTable(doc, assemblies, module.Assembly?.Name?.String ?? string.Empty);
                        var foundDefClass = false;
                        foreach (var rec in doc.Records)
                        {
                            if (rec is BamlDefAttributeRecord def &&
                                strings.TryGetValue(def.NameId, out var defName) &&
                                string.Equals(defName, "Class", StringComparison.Ordinal) &&
                                !string.IsNullOrWhiteSpace(def.Value))
                            {
                                xClasses.Add(XamlRenameMap.NormalizeRuntimeFullName(def.Value));
                                foundDefClass = true;
                            }
                        }

                        if (!foundDefClass)
                        {
                            var rootElem = doc.Records.OfType<BamlElementStartRecord>().FirstOrDefault();
                            if (rootElem is not null &&
                                types.TryGetValue(rootElem.TypeId, out var rootType) &&
                                !string.IsNullOrEmpty(rootType.FullName))
                            {
                                xClasses.Add(rootType.FullName);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is BadImageFormatException or FormatException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
                {
                    // Handled during full analysis below.
                }
            }
            else if (name.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var xdoc = XamlResourceRewriter.LoadXmlSafely(embedded.CreateReader().ToArray());
                    var xClass = xdoc.Root is not null
                        ? XamlResourceRewriter.GetXAttribute(xdoc.Root, "Class")?.Value
                        : null;
                    if (!string.IsNullOrWhiteSpace(xClass))
                        xClasses.Add(XamlRenameMap.NormalizeRuntimeFullName(xClass));
                }
                catch (Exception ex) when (ex is XmlException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
                {
                    // Handled during full analysis below.
                }
            }
        }

        return xClasses;
    }

    private static void AnalyzeGResources(
        ModuleDef module,
        string currentAsm,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan,
        ICollection<string>? warnings)
    {
        foreach (var resource in module.Resources)
        {
            if (resource is not EmbeddedResource embedded)
                continue;

            var resName = embedded.Name?.String;
            if (string.IsNullOrEmpty(resName) ||
                !resName.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var ms = new MemoryStream(embedded.CreateReader().ToArray(), writable: false);
                using var reader = new ResourceReader(ms);
                var enumerator = reader.GetEnumerator();
                while (enumerator.MoveNext())
                {
                    if (enumerator.Key is not string entryName)
                        continue;

                    reader.GetResourceData(entryName, out var resType, out var resData);
                    if (!string.Equals(resType, XamlResourceRewriter.StreamResourceType, StringComparison.Ordinal) ||
                        resData is null ||
                        resData.Length < 4)
                    {
                        continue;
                    }

                    var len = BinaryPrimitives.ReadInt32LittleEndian(resData);
                    if (len <= 0 || len > resData.Length - 4)
                        continue;

                    var entrySpan = resData.AsSpan(4, len);

                    if (entryName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!BamlDocument.TryRead(entrySpan, out var doc, out var err) || doc is null)
                        {
                            var fallback = new HashSet<string>(StringComparer.Ordinal);
                            XamlAssemblyInspector.CollectFromBamlFallback(entrySpan, fallback);
                            foreach (var t in fallback)
                                plan.FallbackPreservedTypes.Add(XamlRenameMap.NormalizeRuntimeFullName(t));

                            AddWarning(plan, warnings, $"Skipped BAML rewriting for '{resName}/{entryName}': {err ?? "parse failure"}. Referenced types preserved.");
                            continue;
                        }

                        AnalyzeBamlDocument(doc, currentAsm, typeIndex, plan);
                    }
                    else if (entryName.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase) ||
                             XbfDocument.IsXbfV2(entrySpan))
                    {
                        if (!XbfDocument.TryParse(entrySpan, out var xbfDoc) || xbfDoc is null)
                        {
                            AddWarning(plan, warnings, $"Skipped XBF rewriting for '{resName}/{entryName}': invalid or unsupported XBF v2 payload.");
                            continue;
                        }

                        AnalyzeXbfDocument(xbfDoc, currentAsm, typeIndex, plan);
                    }
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or FormatException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                AddWarning(plan, warnings, $"Could not read resource container '{resName}' for XAML analysis: {ex.Message}");
            }
        }
    }

    private static void AnalyzeBamlDocument(
        BamlDocument doc,
        string currentAsm,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan)
    {
        var assemblies = XamlResourceRewriter.CollectAssemblyTable(doc);
        var types = XamlResourceRewriter.CollectTypeTable(doc, assemblies, currentAsm);
        var attrs = XamlResourceRewriter.CollectAttributeTable(doc);
        var strings = XamlResourceRewriter.CollectStringTable(doc);
        var prefixMap = XamlResourceRewriter.CollectBamlPrefixMap(doc, assemblies, currentAsm);

        foreach (var (_, (asm, fullName)) in types)
        {
            if (typeIndex.Contains(asm, fullName))
                plan.RewritableTypes.Add(fullName);
        }

        string? xClass = null;
        var namedElements = XamlResourceRewriter.CollectNamedElementsFromBaml(doc, types, attrs, strings);
        foreach (var rec in doc.Records)
        {
            if (rec is BamlDefAttributeRecord def &&
                strings.TryGetValue(def.NameId, out var defName) &&
                string.Equals(defName, "Class", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(def.Value))
            {
                xClass = XamlRenameMap.NormalizeRuntimeFullName(def.Value);
                if (typeIndex.Contains(currentAsm, xClass))
                    plan.RewritableTypes.Add(xClass);
            }
        }

        if (xClass is null)
        {
            var rootElem = doc.Records.OfType<BamlElementStartRecord>().FirstOrDefault();
            if (rootElem is not null &&
                types.TryGetValue(rootElem.TypeId, out var rootType) &&
                typeIndex.Contains(rootType.Asm, rootType.FullName))
            {
                xClass = rootType.FullName;
            }
        }

        (string Asm, string FullName)? rootDataContext = null;
        if (xClass is not null &&
            plan.XClassDataContexts.TryGetValue(xClass, out var dcSet) &&
            dcSet.Count == 1)
        {
            var singleVm = dcSet.First();
            if (typeIndex.TryFindByFullName(singleVm, out var vmAsm, out _))
                rootDataContext = (vmAsm, singleVm);
        }

        var scopeStack = new Stack<ElementScope>();
        var bindingFrames = new Stack<AnalyzeBindingFrame>();
        var ctorTargetStack = new Stack<XamlResourceRewriter.CtorTarget>();
        var pendingElementDataType = false;

        foreach (var rec in doc.Records)
        {
            switch (rec)
            {
                case BamlElementStartRecord elem:
                {
                    var elemType = types.TryGetValue(elem.TypeId, out var t) ? t : default;
                    var isTemplate = XamlResourceRewriter.IsTemplateElement(elem.TypeId, elemType.FullName);
                    var inheritedDc = isTemplate
                        ? null
                        : (scopeStack.Count > 0 ? scopeStack.Peek().DataContext : rootDataContext);
                    var isBinding = XamlResourceRewriter.IsBindingElement(elem.TypeId, elemType.FullName);
                    var isRelativeSource = XamlResourceRewriter.IsRelativeSourceElement(elem.TypeId, elemType.FullName);
                    scopeStack.Push(new ElementScope(elem.TypeId, elemType.Asm ?? string.Empty, elemType.FullName ?? string.Empty, inheritedDc, isBinding, isRelativeSource));
                    if (isBinding)
                        bindingFrames.Push(new AnalyzeBindingFrame(inheritedDc));
                    else if (isRelativeSource && bindingFrames.Count > 0)
                        bindingFrames.Peek().HasRelativeSource = true;
                    break;
                }
                case BamlNamedElementStartRecord named:
                {
                    var elemType = types.TryGetValue(named.TypeId, out var t) ? t : default;
                    var isTemplate = XamlResourceRewriter.IsTemplateElement(named.TypeId, elemType.FullName);
                    var inheritedDc = isTemplate
                        ? null
                        : (scopeStack.Count > 0 ? scopeStack.Peek().DataContext : rootDataContext);
                    scopeStack.Push(new ElementScope(named.TypeId, elemType.Asm ?? string.Empty, elemType.FullName ?? string.Empty, inheritedDc, IsBinding: false, IsRelativeSource: false));
                    break;
                }
                case BamlElementEndRecord:
                {
                    if (scopeStack.Count > 0)
                    {
                        var closed = scopeStack.Pop();
                        if (closed.IsBinding && bindingFrames.Count > 0)
                        {
                            var frame = bindingFrames.Pop();
                            if (frame.PendingPaths.Count > 0)
                            {
                                var hostElement = FindHostElement(scopeStack);
                                var target = ResolveBindingTarget(
                                    frame.ElementName,
                                    frame.HasExplicitSource,
                                    frame.HasRelativeSource,
                                    frame.RelativeSelf,
                                    frame.AncestorType,
                                    frame.InheritedDataContext,
                                    hostElement,
                                    namedElements);
                                foreach (var pendingPath in frame.PendingPaths)
                                    RecordBindingPath(pendingPath, target, frame.AncestorType is not null && !frame.RelativeSelf, currentAsm, prefixMap, typeIndex, plan);
                            }
                        }
                    }
                    break;
                }
                case BamlPropertyTypeReferenceRecord propType when XamlResourceRewriter.TryGetAttributeInfo(propType.AttributeId, attrs, out var attrInfo):
                {
                    if (propType.AttributeId == XamlResourceRewriter.NameKnownAttributeId)
                        break;

                    var attrName = attrInfo.Name;
                    var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                    if (scopeStack.Count > 0 &&
                        string.Equals(attrName, "DataType", StringComparison.Ordinal) &&
                        types.TryGetValue(propType.TypeId, out var dt))
                    {
                        var cur = scopeStack.Pop();
                        scopeStack.Push(cur with { DataContext = dt });
                        if (typeIndex.Contains(dt.Asm, dt.FullName))
                            plan.RewritableTypes.Add(dt.FullName);
                    }
                    else if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                             string.Equals(attrName, "AncestorType", StringComparison.Ordinal) &&
                             (types.TryGetValue(propType.TypeId, out var ancDt) ||
                              XamlResourceRewriter.TryResolveKnownFrameworkType(propType.TypeId, out ancDt)))
                    {
                        bindingFrames.Peek().AncestorType = ancDt;
                    }
                    else if (curScope.IsBinding && bindingFrames.Count > 0)
                    {
                        if (string.Equals(attrName, "Source", StringComparison.Ordinal))
                            bindingFrames.Peek().HasExplicitSource = true;
                        else if (string.Equals(attrName, "RelativeSource", StringComparison.Ordinal))
                            bindingFrames.Peek().HasRelativeSource = true;
                    }
                    break;
                }
                case BamlPropertyWithExtensionRecord propExt when XamlResourceRewriter.TryGetAttributeInfo(propExt.AttributeId, attrs, out var attrInfo):
                {
                    if (propExt.AttributeId == XamlResourceRewriter.NameKnownAttributeId)
                        break;

                    var attrName = attrInfo.Name;
                    var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                    if (propExt.IsTypeValue)
                    {
                        if (scopeStack.Count > 0 &&
                            string.Equals(attrName, "DataType", StringComparison.Ordinal) &&
                            types.TryGetValue(propExt.ValueId, out var dt))
                        {
                            var cur = scopeStack.Pop();
                            scopeStack.Push(cur with { DataContext = dt });
                            if (typeIndex.Contains(dt.Asm, dt.FullName))
                                plan.RewritableTypes.Add(dt.FullName);
                        }
                        else if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "AncestorType", StringComparison.Ordinal) &&
                                 (types.TryGetValue(propExt.ValueId, out var ancDt) ||
                                  XamlResourceRewriter.TryResolveKnownFrameworkType(propExt.ValueId, out ancDt)))
                        {
                            bindingFrames.Peek().AncestorType = ancDt;
                        }
                        else if (curScope.IsBinding && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "Source", StringComparison.Ordinal))
                        {
                            bindingFrames.Peek().HasExplicitSource = true;
                        }
                    }
                    else if (propExt.IsStaticValue)
                    {
                        if (curScope.IsBinding && bindingFrames.Count > 0)
                        {
                            if (string.Equals(attrName, "Source", StringComparison.Ordinal))
                            {
                                bindingFrames.Peek().HasExplicitSource = true;
                            }
                            else if (string.Equals(attrName, "RelativeSource", StringComparison.Ordinal))
                            {
                                bindingFrames.Peek().HasRelativeSource = true;
                                if (attrs.TryGetValue(propExt.ValueId, out var rsStatic) &&
                                    XamlResourceRewriter.IsRelativeSourceSelfToken(rsStatic.Name))
                                {
                                    bindingFrames.Peek().RelativeSelf = true;
                                }
                            }
                        }
                        else if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "Mode", StringComparison.Ordinal) &&
                                 attrs.TryGetValue(propExt.ValueId, out var modeStatic) &&
                                 XamlResourceRewriter.IsRelativeSourceSelfToken(modeStatic.Name))
                        {
                            bindingFrames.Peek().RelativeSelf = true;
                        }
                    }
                    else if (strings.TryGetValue(propExt.ValueId, out var extStr))
                    {
                        if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                            string.Equals(attrName, "AncestorType", StringComparison.Ordinal) &&
                            XamlResourceRewriter.TryResolveTypeReference(extStr, currentAsm, prefixMap, out var ancAsm, out var ancFull, typeIndex.Contains))
                        {
                            bindingFrames.Peek().AncestorType = (ancAsm, ancFull);
                        }
                        else if (curScope.IsBinding && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "Source", StringComparison.Ordinal))
                        {
                            bindingFrames.Peek().HasExplicitSource = true;
                        }
                        else if (curScope.IsBinding && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "RelativeSource", StringComparison.Ordinal))
                        {
                            var frame = bindingFrames.Peek();
                            frame.HasRelativeSource = true;
                            if (XamlResourceRewriter.TryParseRelativeSource(extStr, currentAsm, prefixMap, out var isSelf, out var anc, typeIndex.Contains))
                            {
                                frame.RelativeSelf = isSelf;
                                frame.AncestorType = anc;
                            }
                        }
                        else
                        {
                            AnalyzePropertyString(attrName, extStr, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
                        }
                    }
                    break;
                }
                case BamlPropertyWithStaticResourceIdRecord propStaticRes when XamlResourceRewriter.TryGetAttributeInfo(propStaticRes.AttributeId, attrs, out var attrInfo):
                {
                    if (scopeStack.Count > 0 && scopeStack.Peek().IsBinding && bindingFrames.Count > 0)
                    {
                        if (string.Equals(attrInfo.Name, "Source", StringComparison.Ordinal))
                            bindingFrames.Peek().HasExplicitSource = true;
                        else if (string.Equals(attrInfo.Name, "RelativeSource", StringComparison.Ordinal))
                            bindingFrames.Peek().HasRelativeSource = true;
                    }
                    break;
                }
                case BamlPropertyRecord prop when XamlResourceRewriter.TryGetAttributeInfo(prop.AttributeId, attrs, out var attrInfo):
                {
                    if (prop.AttributeId == XamlResourceRewriter.NameKnownAttributeId ||
                        attrInfo.Usage == 3 ||
                        string.Equals(attrInfo.Name, "Name", StringComparison.Ordinal))
                    {
                        break;
                    }

                    HandleAnalyzePropertyValue(attrInfo.Name, prop.Value, scopeStack, bindingFrames, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
                    break;
                }
                case BamlPropertyWithConverterRecord propConv when XamlResourceRewriter.TryGetAttributeInfo(propConv.AttributeId, attrs, out var attrInfo):
                {
                    if (propConv.AttributeId == XamlResourceRewriter.NameKnownAttributeId ||
                        attrInfo.Usage == 3 ||
                        string.Equals(attrInfo.Name, "Name", StringComparison.Ordinal))
                    {
                        break;
                    }

                    HandleAnalyzePropertyValue(attrInfo.Name, propConv.Value, scopeStack, bindingFrames, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
                    break;
                }
                case BamlPropertyStringReferenceRecord propStr when XamlResourceRewriter.TryGetAttributeInfo(propStr.AttributeId, attrs, out var attrInfo):
                {
                    if (propStr.AttributeId == XamlResourceRewriter.NameKnownAttributeId ||
                        attrInfo.Usage == 3 ||
                        string.Equals(attrInfo.Name, "Name", StringComparison.Ordinal))
                    {
                        break;
                    }

                    if (strings.TryGetValue(propStr.StringId, out var strVal))
                        HandleAnalyzePropertyValue(attrInfo.Name, strVal, scopeStack, bindingFrames, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
                    break;
                }
                case BamlPropertyComplexStartRecord propComplex when XamlResourceRewriter.TryGetAttributeInfo(propComplex.AttributeId, attrs, out var attrInfo):
                {
                    if (string.Equals(attrInfo.Name, "DataType", StringComparison.Ordinal))
                        pendingElementDataType = true;

                    if (scopeStack.Count > 0 && scopeStack.Peek().IsBinding && bindingFrames.Count > 0)
                    {
                        if (string.Equals(attrInfo.Name, "Source", StringComparison.Ordinal))
                            bindingFrames.Peek().HasExplicitSource = true;
                        else if (string.Equals(attrInfo.Name, "RelativeSource", StringComparison.Ordinal))
                            bindingFrames.Peek().HasRelativeSource = true;
                    }
                    break;
                }
                case BamlPropertyComplexEndRecord:
                    pendingElementDataType = false;
                    break;
                case BamlConstructorParametersStartRecord:
                {
                    var cur = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                    ctorTargetStack.Push(
                        cur.IsBinding ? XamlResourceRewriter.CtorTarget.Binding :
                        cur.IsRelativeSource ? XamlResourceRewriter.CtorTarget.RelativeSource :
                        XamlResourceRewriter.CtorTarget.None);
                    break;
                }
                case BamlConstructorParametersEndRecord:
                    if (ctorTargetStack.Count > 0)
                        ctorTargetStack.Pop();
                    break;
                case BamlTextRecord txt:
                {
                    var ctorTarget = ctorTargetStack.Count > 0 ? ctorTargetStack.Peek() : XamlResourceRewriter.CtorTarget.None;
                    if (ctorTarget == XamlResourceRewriter.CtorTarget.Binding && bindingFrames.Count > 0)
                    {
                        bindingFrames.Peek().PendingPaths.Add(txt.Value);
                    }
                    else if (ctorTarget == XamlResourceRewriter.CtorTarget.RelativeSource && bindingFrames.Count > 0)
                    {
                        if (XamlResourceRewriter.IsRelativeSourceSelfToken(txt.Value))
                            bindingFrames.Peek().RelativeSelf = true;
                    }
                    else if (pendingElementDataType && scopeStack.Count > 0 &&
                             XamlResourceRewriter.TryResolveTypeReference(txt.Value, currentAsm, prefixMap, out var dtAsm, out var dtFullName, typeIndex.Contains))
                    {
                        var cur = scopeStack.Pop();
                        scopeStack.Push(cur with { DataContext = (dtAsm, dtFullName) });
                    }
                    break;
                }
                case BamlTextWithConverterRecord txtConv:
                {
                    var ctorTarget = ctorTargetStack.Count > 0 ? ctorTargetStack.Peek() : XamlResourceRewriter.CtorTarget.None;
                    if (ctorTarget == XamlResourceRewriter.CtorTarget.Binding && bindingFrames.Count > 0)
                    {
                        bindingFrames.Peek().PendingPaths.Add(txtConv.Value);
                    }
                    else if (ctorTarget == XamlResourceRewriter.CtorTarget.RelativeSource && bindingFrames.Count > 0)
                    {
                        if (XamlResourceRewriter.IsRelativeSourceSelfToken(txtConv.Value))
                            bindingFrames.Peek().RelativeSelf = true;
                    }
                    break;
                }
                case BamlTextWithIdRecord txtId when strings.TryGetValue(txtId.ValueId, out var s):
                {
                    var ctorTarget = ctorTargetStack.Count > 0 ? ctorTargetStack.Peek() : XamlResourceRewriter.CtorTarget.None;
                    if (ctorTarget == XamlResourceRewriter.CtorTarget.Binding && bindingFrames.Count > 0)
                    {
                        bindingFrames.Peek().PendingPaths.Add(s);
                    }
                    else if (ctorTarget == XamlResourceRewriter.CtorTarget.RelativeSource && bindingFrames.Count > 0)
                    {
                        if (XamlResourceRewriter.IsRelativeSourceSelfToken(s))
                            bindingFrames.Peek().RelativeSelf = true;
                    }
                    break;
                }
            }
        }
    }

    private static void HandleAnalyzePropertyValue(
        string attrName,
        string value,
        Stack<ElementScope> scopeStack,
        Stack<AnalyzeBindingFrame> bindingFrames,
        string? xClass,
        string currentAsm,
        Dictionary<string, (string Asm, string FullName)> namedElements,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan)
    {
        var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
        if (curScope.IsBinding && bindingFrames.Count > 0)
        {
            var frame = bindingFrames.Peek();
            if (string.Equals(attrName, "Path", StringComparison.Ordinal))
            {
                frame.PendingPaths.Add(value);
                return;
            }
            if (string.Equals(attrName, "ElementName", StringComparison.Ordinal))
            {
                frame.ElementName = value;
                return;
            }
            if (string.Equals(attrName, "Source", StringComparison.Ordinal))
            {
                frame.HasExplicitSource = true;
                AnalyzePropertyString(attrName, value, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
                return;
            }
            if (string.Equals(attrName, "RelativeSource", StringComparison.Ordinal))
            {
                frame.HasRelativeSource = true;
                if (XamlResourceRewriter.TryParseRelativeSource(value, currentAsm, prefixMap, out var isSelf, out var anc, typeIndex.Contains))
                {
                    frame.RelativeSelf = isSelf;
                    frame.AncestorType = anc;
                }
                AnalyzePropertyString(attrName, value, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
                return;
            }
        }
        else if (curScope.IsRelativeSource && bindingFrames.Count > 0)
        {
            var frame = bindingFrames.Peek();
            if (string.Equals(attrName, "Mode", StringComparison.Ordinal))
            {
                frame.RelativeSelf = XamlResourceRewriter.IsRelativeSourceSelfToken(value);
                return;
            }
            if (string.Equals(attrName, "AncestorType", StringComparison.Ordinal))
            {
                if (XamlResourceRewriter.TryExtractTypeArg(value, currentAsm, prefixMap, out var ancAsm, out var ancFull, typeIndex.Contains))
                    frame.AncestorType = (ancAsm, ancFull);
                return;
            }
        }

        AnalyzePropertyString(attrName, value, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
    }

    private static void AnalyzeEmbeddedXamlResources(
        ModuleDef module,
        string currentAsm,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan,
        ICollection<string>? warnings)
    {
        foreach (var resource in module.Resources)
        {
            if (resource is not EmbeddedResource embedded)
                continue;

            var resName = embedded.Name?.String;
            if (string.IsNullOrEmpty(resName) ||
                !resName.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            XDocument xdoc;
            try
            {
                xdoc = XamlResourceRewriter.LoadXmlSafely(embedded.CreateReader().ToArray());
            }
            catch (Exception ex) when (ex is XmlException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                AddWarning(plan, warnings, $"Skipped embedded XAML resource '{resName}': {ex.Message}");
                continue;
            }

            if (xdoc.Root is null)
                continue;

            var rootPrefixMap = XamlResourceRewriter.BuildXmlPrefixMap(xdoc.Root, currentAsm, parentMap: null);
            var namedElements = new Dictionary<string, (string Asm, string FullName)>(StringComparer.Ordinal);
            XamlResourceRewriter.CollectNamedElementsFromXml(xdoc.Root, currentAsm, rootPrefixMap, namedElements, typeIndex.Contains);

            var xClassAttr = XamlResourceRewriter.GetXAttribute(xdoc.Root, "Class")?.Value;
            string? xClass = !string.IsNullOrWhiteSpace(xClassAttr)
                ? XamlRenameMap.NormalizeRuntimeFullName(xClassAttr)
                : null;

            (string Asm, string FullName)? rootDc = null;
            if (xClass is not null)
            {
                if (typeIndex.Contains(currentAsm, xClass))
                    plan.RewritableTypes.Add(xClass);

                if (plan.XClassDataContexts.TryGetValue(xClass, out var dcSet) && dcSet.Count == 1)
                {
                    var singleVm = dcSet.First();
                    if (typeIndex.TryFindByFullName(singleVm, out var vmAsm, out _))
                        rootDc = (vmAsm, singleVm);
                }
            }

            AnalyzeXmlElement(xdoc.Root, currentAsm, xClass, rootDc, namedElements, parentPrefixMap: null, typeIndex, plan);
        }
    }

    private static void AnalyzeEmbeddedXbfResources(
        ModuleDef module,
        string currentAsm,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan,
        ICollection<string>? warnings)
    {
        foreach (var resource in module.Resources)
        {
            if (resource is not EmbeddedResource embedded)
                continue;

            var resName = embedded.Name?.String ?? string.Empty;
            if (resName.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase) ||
                resName.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] rawBytes;
            try
            {
                rawBytes = embedded.CreateReader().ToArray();
            }
            catch (Exception ex) when (ex is BadImageFormatException or FormatException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                if (resName.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase))
                    AddWarning(plan, warnings, $"Skipped embedded XBF resource '{resName}': {ex.Message}");
                continue;
            }

            var isXbfByName = resName.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase);
            if (!isXbfByName && !XbfDocument.IsXbfV2(rawBytes))
                continue;

            if (!XbfDocument.TryParse(rawBytes, out var xbfDoc) || xbfDoc is null)
            {
                AddWarning(plan, warnings, $"Skipped embedded XBF resource '{resName}': invalid or unsupported XBF v2 payload.");
                continue;
            }

            AnalyzeXbfDocument(xbfDoc, currentAsm, typeIndex, plan);
        }
    }

    private static void AnalyzeXbfDocument(
        XbfDocument doc,
        string currentAsm,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan)
    {
        foreach (var (asmSimpleName, fullTypeName) in doc.ExtractReferencedTypes())
        {
            var normalized = XamlRenameMap.NormalizeRuntimeFullName(fullTypeName);
            var effectiveAsm = string.IsNullOrEmpty(asmSimpleName) ? currentAsm : asmSimpleName;
            if (typeIndex.Contains(effectiveAsm, normalized) ||
                (string.Equals(effectiveAsm, currentAsm, StringComparison.OrdinalIgnoreCase) &&
                 typeIndex.Contains(currentAsm, normalized)))
            {
                plan.RewritableTypes.Add(normalized);
            }
        }
    }

    private static void AnalyzeXmlElement(
        XElement element,
        string currentAsm,
        string? xClass,
        (string Asm, string FullName)? inheritedDc,
        Dictionary<string, (string Asm, string FullName)> namedElements,
        Dictionary<string, List<(string ClrNs, string AsmName)>>? parentPrefixMap,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan)
    {
        var prefixMap = XamlResourceRewriter.BuildXmlPrefixMap(element, currentAsm, parentPrefixMap);
        var elemType = XamlResourceRewriter.ResolveXmlElementType(element, currentAsm, prefixMap, uriToPrefix: null, typeIndex.Contains);
        if (elemType is { } et && typeIndex.Contains(et.Asm, et.FullName))
            plan.RewritableTypes.Add(et.FullName);

        var currentDc = XamlResourceRewriter.IsTemplateXmlElement(element, elemType) ? null : inheritedDc;
        var dataTypeAttr = element.Attribute("DataType")?.Value ?? XamlResourceRewriter.GetXAttribute(element, "DataType")?.Value;
        if (!string.IsNullOrWhiteSpace(dataTypeAttr))
        {
            if (XamlResourceRewriter.TryExtractTypeArg(dataTypeAttr, currentAsm, prefixMap, out var dtAsm, out var dtFullName, typeIndex.Contains))
            {
                currentDc = (dtAsm, dtFullName);
                if (typeIndex.Contains(dtAsm, dtFullName))
                    plan.RewritableTypes.Add(dtFullName);
            }
        }

        var targetTypeAttr = element.Attribute("TargetType")?.Value;
        if (!string.IsNullOrWhiteSpace(targetTypeAttr) &&
            XamlResourceRewriter.TryExtractTypeArg(targetTypeAttr, currentAsm, prefixMap, out var ttAsm, out var ttFullName, typeIndex.Contains) &&
            typeIndex.Contains(ttAsm, ttFullName))
        {
            plan.RewritableTypes.Add(ttFullName);
        }

        var scopeStack = new Stack<ElementScope>();
        scopeStack.Push(new ElementScope(0, elemType?.Asm ?? string.Empty, elemType?.FullName ?? string.Empty, currentDc, IsBinding: false, IsRelativeSource: false));

        foreach (var attr in element.Attributes())
        {
            if (attr.IsNamespaceDeclaration)
                continue;

            var value = attr.Value;
            if (value.StartsWith("{", StringComparison.Ordinal) && !value.StartsWith("{}", StringComparison.Ordinal))
            {
                AnalyzeMarkupExtension(value, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
            }
        }

        foreach (var child in element.Elements())
        {
            AnalyzeXmlElement(child, currentAsm, xClass, currentDc, namedElements, prefixMap, typeIndex, plan);
        }
    }

    private static void AnalyzePropertyString(
        string attrName,
        string value,
        Stack<ElementScope> scopeStack,
        string? xClass,
        string currentAsm,
        Dictionary<string, (string Asm, string FullName)> namedElements,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (string.Equals(attrName, "DataType", StringComparison.Ordinal) && scopeStack.Count > 0)
        {
            if (XamlResourceRewriter.TryExtractTypeArg(value, currentAsm, prefixMap, out var dtAsm, out var dtFullName, typeIndex.Contains))
            {
                var cur = scopeStack.Pop();
                scopeStack.Push(cur with { DataContext = (dtAsm, dtFullName) });
                if (typeIndex.Contains(dtAsm, dtFullName))
                    plan.RewritableTypes.Add(dtFullName);
            }
            return;
        }

        if (value.StartsWith("{", StringComparison.Ordinal) && !value.StartsWith("{}", StringComparison.Ordinal))
        {
            AnalyzeMarkupExtension(value, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
        }
    }

    private static void AnalyzeMarkupExtension(
        string expression,
        Stack<ElementScope> scopeStack,
        string? xClass,
        string currentAsm,
        Dictionary<string, (string Asm, string FullName)> namedElements,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan)
    {
        if (!XamlResourceRewriter.TryParseMarkupExtension(expression, out var extName, out var positionalArgs, out var namedArgs))
            return;

        var isBinding = string.Equals(extName, "Binding", StringComparison.Ordinal);
        var isXBind = string.Equals(extName, "x:Bind", StringComparison.Ordinal) ||
                      string.Equals(extName, "Bind", StringComparison.Ordinal);

        if (isBinding || isXBind)
        {
            string? path = null;
            if (namedArgs.TryGetValue("Path", out var pVal))
                path = pVal;
            else if (positionalArgs.Count > 0)
                path = positionalArgs[0];

            var currentScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
            (string Asm, string FullName)? target = null;

            if (isXBind)
            {
                if (currentScope.DataContext is not null)
                    target = currentScope.DataContext;
                else if (xClass is not null && typeIndex.Contains(currentAsm, xClass))
                    target = (currentAsm, xClass);
            }
            else
            {
                namedArgs.TryGetValue("ElementName", out var elemName);
                var hasExplicitSource = namedArgs.ContainsKey("Source");
                var hasRelativeSource = namedArgs.TryGetValue("RelativeSource", out var relExpr);
                var relSelf = false;
                (string Asm, string FullName)? ancestor = null;
                if (hasRelativeSource)
                    XamlResourceRewriter.TryParseRelativeSource(relExpr!, currentAsm, prefixMap, out relSelf, out ancestor, typeIndex.Contains);

                var hostElement = FindHostElement(scopeStack);
                target = ResolveBindingTarget(
                    elemName, hasExplicitSource, hasRelativeSource, relSelf, ancestor,
                    currentScope.DataContext, hostElement, namedElements);
            }

            if (!string.IsNullOrWhiteSpace(path))
                RecordBindingPath(path, target, targetIsExplicitExternalType: false, currentAsm, prefixMap, typeIndex, plan);
        }

        foreach (var arg in positionalArgs)
        {
            if (arg.StartsWith("{", StringComparison.Ordinal) && !arg.StartsWith("{}", StringComparison.Ordinal))
                AnalyzeMarkupExtension(arg, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
        }

        foreach (var (_, arg) in namedArgs)
        {
            if (arg.StartsWith("{", StringComparison.Ordinal) && !arg.StartsWith("{}", StringComparison.Ordinal))
                AnalyzeMarkupExtension(arg, scopeStack, xClass, currentAsm, namedElements, prefixMap, typeIndex, plan);
        }
    }

    private static (string Asm, string FullName)? ResolveBindingTarget(
        string? elementName,
        bool hasExplicitSource,
        bool hasRelativeSource,
        bool relativeSelf,
        (string Asm, string FullName)? ancestorType,
        (string Asm, string FullName)? inheritedDataContext,
        (string Asm, string FullName)? hostElement,
        Dictionary<string, (string Asm, string FullName)> namedElements)
    {
        if (hasExplicitSource)
            return null;

        if (hasRelativeSource)
        {
            if (relativeSelf)
                return hostElement;

            return ancestorType;
        }

        if (!string.IsNullOrWhiteSpace(elementName))
            return namedElements.TryGetValue(elementName, out var named) ? named : null;

        return inheritedDataContext;
    }

    private static (string Asm, string FullName)? FindHostElement(Stack<ElementScope> scopeStack)
    {
        foreach (var scope in scopeStack)
        {
            if (XamlResourceRewriter.IsBindingWrapperElement(scope.TypeId, scope.ElementFullName))
                continue;

            return string.IsNullOrEmpty(scope.ElementFullName)
                ? null
                : (scope.ElementAsm, scope.ElementFullName);
        }

        return null;
    }

    private static void RecordBindingPath(
        string rawPath,
        (string Asm, string FullName)? target,
        bool targetIsExplicitExternalType,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        ModuleTypeIndex typeIndex,
        XamlRewritePlan plan)
    {
        var path = rawPath.Trim();
        if (path.Length == 0 || string.Equals(path, ".", StringComparison.Ordinal))
            return;

        var segments = XamlResourceRewriter.SplitBindingPathSegments(path);
        if (segments.Count == 0)
            return;

        if (target is null)
        {
            MarkUnresolvedSegments(segments, plan);
            return;
        }

        var curAsm = target.Value.Asm;
        var curType = target.Value.FullName;

        if (!typeIndex.Contains(curAsm, curType))
        {
            if (targetIsExplicitExternalType && !typeIndex.HasPropertyOnAnySubtype(curType, segments[0].PropertyName))
                return;

            MarkUnresolvedSegments(segments, plan);
            return;
        }

        var resolvedAny = false;
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.IsAttached)
            {
                if (XamlResourceRewriter.TryResolveTypeReference(seg.AttachedOwnerToken!, currentAsm, prefixMap, out var ownerAsm, out var ownerFullName, typeIndex.Contains) &&
                    typeIndex.TryResolveProperty(ownerAsm, ownerFullName, seg.PropertyName, out var resolvedOwnerAsm, out var resolvedOwnerType, out var nextType))
                {
                    plan.RenamableBindingProperties.Add((resolvedOwnerType, seg.PropertyName));
                    plan.StaticallyBoundTypes.Add(resolvedOwnerType);
                    resolvedAny = true;
                    if (nextType is null)
                    {
                        MarkUnresolvedSegments(segments.Skip(i + 1), plan);
                        return;
                    }

                    curAsm = nextType.Value.Asm;
                    curType = nextType.Value.FullName;
                    if (seg.HasIndexer)
                    {
                        MarkUnresolvedSegments(segments.Skip(i + 1), plan);
                        return;
                    }
                    continue;
                }

                MarkUnresolvedSegments(segments.Skip(i), plan);
                return;
            }

            if (typeIndex.TryResolveProperty(curAsm, curType, seg.PropertyName, out _, out var declOwnerType, out var propNextType))
            {
                plan.RenamableBindingProperties.Add((declOwnerType, seg.PropertyName));
                plan.StaticallyBoundTypes.Add(declOwnerType);
                resolvedAny = true;

                if (seg.HasIndexer || i == segments.Count - 1)
                {
                    if (seg.HasIndexer && i < segments.Count - 1)
                        MarkUnresolvedSegments(segments.Skip(i + 1), plan);
                    return;
                }

                if (propNextType is null || !typeIndex.Contains(propNextType.Value.Asm, propNextType.Value.FullName))
                {
                    MarkUnresolvedSegments(segments.Skip(i + 1), plan);
                    return;
                }

                curAsm = propNextType.Value.Asm;
                curType = propNextType.Value.FullName;
            }
            else
            {
                MarkUnresolvedSegments(segments.Skip(i), plan);
                return;
            }
        }

        if (resolvedAny)
            plan.StaticallyBoundTypes.Add(target.Value.FullName);
    }

    private static void MarkUnresolvedSegments(IEnumerable<XamlResourceRewriter.BindingPathSegment> segments, XamlRewritePlan plan)
    {
        foreach (var seg in segments)
        {
            if (XamlResourceRewriter.IsPlainIdentifier(seg.PropertyName))
                plan.PreservedUnresolvedBindingPaths.Add(seg.PropertyName);
        }
    }

    private static void AddWarning(XamlRewritePlan plan, ICollection<string>? externalWarnings, string message)
    {
        plan.Warnings.Add(message);
        externalWarnings?.Add(message);
    }

    private readonly record struct ElementScope(
        short TypeId,
        string ElementAsm,
        string ElementFullName,
        (string Asm, string FullName)? DataContext,
        bool IsBinding,
        bool IsRelativeSource);

    private sealed class AnalyzeBindingFrame((string Asm, string FullName)? inheritedDataContext)
    {
        public (string Asm, string FullName)? InheritedDataContext { get; } = inheritedDataContext;
        public string? ElementName { get; set; }
        public bool HasExplicitSource { get; set; }
        public bool HasRelativeSource { get; set; }
        public bool RelativeSelf { get; set; }
        public (string Asm, string FullName)? AncestorType { get; set; }
        public List<string> PendingPaths { get; } = [];
    }

    private sealed class ModuleTypeIndex
    {
        private readonly Dictionary<(string Asm, string FullName), TypeDef> _byKey = [];
        private readonly Dictionary<string, List<(string Asm, TypeDef Type)>> _byFullName = new(StringComparer.Ordinal);

        public static ModuleTypeIndex Build(IEnumerable<ModuleDef> modules)
        {
            var index = new ModuleTypeIndex();
            foreach (var module in modules)
            {
                var asmName = module.Assembly?.Name?.String ?? string.Empty;
                foreach (var type in module.GetTypes())
                {
                    var fullName = XamlRenameMap.NormalizeRuntimeFullName(type.FullName);
                    index._byKey[(asmName, fullName)] = type;
                    if (!index._byFullName.TryGetValue(fullName, out var list))
                    {
                        list = [];
                        index._byFullName[fullName] = list;
                    }

                    list.Add((asmName, type));
                }
            }

            return index;
        }

        public bool Contains(string asm, string fullName) =>
            _byKey.ContainsKey((asm, XamlRenameMap.NormalizeRuntimeFullName(fullName)));

        public bool HasPropertyOnAnySubtype(string baseTypeFullName, string propertyName)
        {
            var normalizedBase = XamlRenameMap.NormalizeRuntimeFullName(baseTypeFullName);
            foreach (var type in _byKey.Values)
            {
                if (!InheritsFrom(type, normalizedBase))
                    continue;

                foreach (var prop in type.Properties)
                {
                    if (string.Equals(prop.Name?.String, propertyName, StringComparison.Ordinal))
                        return true;
                }
            }

            return false;
        }

        private static bool InheritsFrom(TypeDef type, string targetBaseFullName)
        {
            var visited = new HashSet<TypeDef>();
            var cur = type.BaseType;
            while (cur is not null)
            {
                var curName = XamlRenameMap.NormalizeRuntimeFullName(cur.FullName);
                if (string.Equals(curName, targetBaseFullName, StringComparison.Ordinal))
                    return true;

                var resolved = cur.ResolveTypeDef();
                if (resolved is null || !visited.Add(resolved))
                    break;

                cur = resolved.BaseType;
            }

            return false;
        }

        public bool TryFindByFullName(string fullName, out string asmName, out TypeDef type)
        {
            if (_byFullName.TryGetValue(XamlRenameMap.NormalizeRuntimeFullName(fullName), out var list) && list.Count == 1)
            {
                asmName = list[0].Asm;
                type = list[0].Type;
                return true;
            }

            asmName = string.Empty;
            type = null!;
            return false;
        }

        public bool TryResolveProperty(
            string asm,
            string fullName,
            string propertyName,
            out string ownerAsm,
            out string ownerFullName,
            out (string Asm, string FullName)? propertyType)
        {
            var curAsm = asm;
            var curFullName = XamlRenameMap.NormalizeRuntimeFullName(fullName);
            var visited = new HashSet<(string, string)>();

            while (visited.Add((curAsm, curFullName)) && _byKey.TryGetValue((curAsm, curFullName), out var typeDef))
            {
                foreach (var prop in typeDef.Properties)
                {
                    if (!string.Equals(prop.Name?.String, propertyName, StringComparison.Ordinal))
                        continue;

                    ownerAsm = curAsm;
                    ownerFullName = curFullName;
                    propertyType = ExtractPropertyType(prop.PropertySig?.RetType);
                    return true;
                }

                var baseDef = typeDef.BaseType?.ResolveTypeDef();
                if (baseDef is null)
                    break;

                curAsm = baseDef.Module?.Assembly?.Name?.String ?? string.Empty;
                curFullName = XamlRenameMap.NormalizeRuntimeFullName(baseDef.FullName);
            }

            ownerAsm = string.Empty;
            ownerFullName = string.Empty;
            propertyType = null;
            return false;
        }

        private (string Asm, string FullName)? ExtractPropertyType(TypeSig? sig)
        {
            if (sig is null)
                return null;

            var tdr = sig.ToTypeDefOrRef();
            var def = tdr as TypeDef ?? tdr?.ResolveTypeDef();
            if (def is null)
                return null;

            var asm = def.Module?.Assembly?.Name?.String ?? string.Empty;
            var fullName = XamlRenameMap.NormalizeRuntimeFullName(def.FullName);
            return _byKey.ContainsKey((asm, fullName)) ? (asm, fullName) : null;
        }
    }
}

/// <summary>
/// Rewrites compiled WPF BAML streams inside <c>*.g.resources</c>, embedded <c>.xaml</c>
/// resources, and <c>[assembly: XmlnsDefinitionAttribute]</c> declarations to stay synchronized
/// with renamed CLR types, namespaces, and members.
/// </summary>
public static class XamlResourceRewriter
{
    internal const string StreamResourceType = "ResourceTypeCode.Stream";
    internal static readonly XNamespace XNamespaceX = "http://schemas.microsoft.com/winfx/2006/xaml";
    internal static readonly XNamespace XNamespaceX2009 = "http://schemas.microsoft.com/winfx/2009/xaml";

    internal static XAttribute? GetXAttribute(XElement element, string localName) =>
        element.Attribute(XNamespaceX + localName) ?? element.Attribute(XNamespaceX2009 + localName);

    internal static bool IsXAttribute(XAttribute attr, string localName) =>
        attr.Name == XNamespaceX + localName || attr.Name == XNamespaceX2009 + localName;
    private const string ClrNamespacePrefix = "clr-namespace:";
    private const string AssemblyQualifier = ";assembly=";

    // WPF KnownTypes and KnownProperties IDs for optimized BAML records.
    private const short StaticExtensionKnownId = 602;
    private const short TypeExtensionKnownId = 691;
    private const short BindingKnownTypeId = -20;
    private const short ControlTemplateKnownTypeId = -108;
    private const short DataTemplateKnownTypeId = -120;
    private const short HierarchicalDataTemplateKnownTypeId = -271;
    private const short MultiBindingKnownTypeId = -416;
    private const short PriorityBindingKnownTypeId = -487;
    private const short RelativeSourceKnownTypeId = -516;
    private const short WindowKnownTypeId = -739;
    internal const short NameKnownAttributeId = -54;
    internal const short NameKnownStringId = -1;
    internal const short UidKnownStringId = -2;

    internal static bool TryResolveKnownFrameworkType(short typeId, out (string Asm, string FullName) type)
    {
        if (typeId == WindowKnownTypeId)
        {
            type = ("PresentationFramework", "System.Windows.Window");
            return true;
        }

        type = default;
        return false;
    }

    internal enum CtorTarget
    {
        None,
        Binding,
        RelativeSource
    }

    internal static bool IsBindingElement(short typeId, string? fullName) =>
        typeId == BindingKnownTypeId ||
        string.Equals(fullName, "System.Windows.Data.Binding", StringComparison.Ordinal);

    internal static bool IsRelativeSourceElement(short typeId, string? fullName) =>
        typeId == RelativeSourceKnownTypeId ||
        string.Equals(fullName, "System.Windows.Data.RelativeSource", StringComparison.Ordinal);

    internal static bool IsBindingWrapperElement(short typeId, string? fullName) =>
        IsBindingElement(typeId, fullName) ||
        IsRelativeSourceElement(typeId, fullName) ||
        typeId == MultiBindingKnownTypeId ||
        typeId == PriorityBindingKnownTypeId ||
        string.Equals(fullName, "System.Windows.Data.MultiBinding", StringComparison.Ordinal) ||
        string.Equals(fullName, "System.Windows.Data.PriorityBinding", StringComparison.Ordinal);

    internal static bool IsTemplateElement(short typeId, string? fullName) =>
        typeId == DataTemplateKnownTypeId ||
        typeId == HierarchicalDataTemplateKnownTypeId ||
        typeId == ControlTemplateKnownTypeId ||
        string.Equals(fullName, "System.Windows.DataTemplate", StringComparison.Ordinal) ||
        string.Equals(fullName, "System.Windows.HierarchicalDataTemplate", StringComparison.Ordinal) ||
        string.Equals(fullName, "System.Windows.Controls.ControlTemplate", StringComparison.Ordinal);

    internal static bool IsTemplateXmlElement(XElement element, (string Asm, string FullName)? resolvedType)
    {
        if (resolvedType is { } rt && IsTemplateElement(0, rt.FullName))
            return true;

        var local = element.Name.LocalName;
        return string.Equals(local, "DataTemplate", StringComparison.Ordinal) ||
               string.Equals(local, "HierarchicalDataTemplate", StringComparison.Ordinal) ||
               string.Equals(local, "ControlTemplate", StringComparison.Ordinal);
    }

    internal static bool IsRelativeSourceSelfToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        return string.Equals(trimmed, "Self", StringComparison.Ordinal) ||
               string.Equals(trimmed, "RelativeSourceMode.Self", StringComparison.Ordinal) ||
               string.Equals(trimmed, "RelativeSource.Self", StringComparison.Ordinal);
    }

    internal static bool TryGetAttributeInfo(
        short attributeId,
        Dictionary<short, (short OwnerTypeId, string Name, byte Usage)> attrs,
        out (short OwnerTypeId, string Name, byte Usage) attrInfo)
    {
        if (attrs.TryGetValue(attributeId, out attrInfo))
            return true;

        if (attributeId < 0)
        {
            attrInfo = (-1, string.Empty, 0);
            return true;
        }

        return false;
    }

    private static bool IsNameAttribute(
        short attributeId,
        Dictionary<short, (short OwnerTypeId, string Name, byte Usage)> attrs) =>
        attributeId == NameKnownAttributeId ||
        (attrs.TryGetValue(attributeId, out var attrInfo) &&
         (attrInfo.Usage == 3 || string.Equals(attrInfo.Name, "Name", StringComparison.Ordinal)));

    internal static Dictionary<string, (string Asm, string FullName)> CollectNamedElementsFromBaml(
        BamlDocument doc,
        Dictionary<short, (string Asm, string FullName)> types,
        Dictionary<short, (short OwnerTypeId, string Name, byte Usage)> attrs,
        Dictionary<short, string> strings)
    {
        var namedElements = new Dictionary<string, (string Asm, string FullName)>(StringComparer.Ordinal);
        var elemStack = new Stack<short>();

        foreach (var rec in doc.Records)
        {
            switch (rec)
            {
                case BamlElementStartRecord elem:
                    elemStack.Push(elem.TypeId);
                    break;
                case BamlNamedElementStartRecord named:
                    elemStack.Push(named.TypeId);
                    if (!string.IsNullOrEmpty(named.RuntimeName) &&
                        types.TryGetValue(named.TypeId, out var namedType))
                    {
                        namedElements[named.RuntimeName] = namedType;
                    }
                    break;
                case BamlElementEndRecord:
                    if (elemStack.Count > 0)
                        elemStack.Pop();
                    break;
                case BamlDefAttributeRecord defAttr when elemStack.Count > 0 &&
                    (defAttr.NameId == NameKnownStringId ||
                     (strings.TryGetValue(defAttr.NameId, out var defAttrName) &&
                      string.Equals(defAttrName, "Name", StringComparison.Ordinal))) &&
                    !string.IsNullOrEmpty(defAttr.Value) &&
                    types.TryGetValue(elemStack.Peek(), out var ownerType):
                    namedElements[defAttr.Value] = ownerType;
                    break;
                case BamlPropertyRecord prop when elemStack.Count > 0 &&
                    IsNameAttribute(prop.AttributeId, attrs) &&
                    !string.IsNullOrEmpty(prop.Value) &&
                    types.TryGetValue(elemStack.Peek(), out var ownerType):
                    namedElements[prop.Value] = ownerType;
                    break;
                case BamlPropertyWithConverterRecord propConv when elemStack.Count > 0 &&
                    IsNameAttribute(propConv.AttributeId, attrs) &&
                    !string.IsNullOrEmpty(propConv.Value) &&
                    types.TryGetValue(elemStack.Peek(), out var ownerType):
                    namedElements[propConv.Value] = ownerType;
                    break;
                case BamlPropertyStringReferenceRecord propStr when elemStack.Count > 0 &&
                    IsNameAttribute(propStr.AttributeId, attrs) &&
                    strings.TryGetValue(propStr.StringId, out var nameVal) &&
                    !string.IsNullOrEmpty(nameVal) &&
                    types.TryGetValue(elemStack.Peek(), out var ownerType):
                    namedElements[nameVal] = ownerType;
                    break;
            }
        }

        return namedElements;
    }

    /// <summary>
    /// Rewrites all <c>.baml</c> streams inside <c>*.g.resources</c> embedded resources using
    /// <see cref="ResourceReader.GetResourceData"/> / <see cref="ResourceWriter.AddResourceData"/>
    /// (never deserializing resource values with <c>BinaryFormatter</c>).
    /// Non-BAML entries are copied verbatim.
    /// </summary>
    public static int RewriteGResources(
        ModuleDef module,
        XamlRenameMap map,
        IList<string> warnings,
        XamlRewritePlan? plan = null,
        bool stripDebugInfo = false)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(warnings);

        var currentAsm = module.Assembly?.Name?.String ?? string.Empty;
        var rewrittenCount = 0;

        for (var i = 0; i < module.Resources.Count; i++)
        {
            if (module.Resources[i] is not EmbeddedResource embedded)
                continue;

            var resName = embedded.Name?.String;
            if (string.IsNullOrEmpty(resName) ||
                !resName.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var rawContainer = embedded.CreateReader().ToArray();
                var entries = new List<(string Name, string TypeName, byte[] Data)>();
                var containerModified = false;

                using (var readStream = new MemoryStream(rawContainer, writable: false))
                using (var reader = new ResourceReader(readStream))
                {
                    var enumerator = reader.GetEnumerator();
                    while (enumerator.MoveNext())
                    {
                        if (enumerator.Key is not string entryName)
                            continue;

                        reader.GetResourceData(entryName, out var resType, out var resData);
                        if (string.Equals(resType, StreamResourceType, StringComparison.Ordinal) &&
                            resData is not null &&
                            resData.Length >= 4)
                        {
                            var streamLen = BinaryPrimitives.ReadInt32LittleEndian(resData);
                            if (streamLen > 0 && streamLen <= resData.Length - 4)
                            {
                                var payloadSpan = resData.AsSpan(4, streamLen);
                                if (entryName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase))
                                {
                                    var bamlBytes = payloadSpan.ToArray();
                                    var rewrittenBaml = RewriteBaml(bamlBytes, currentAsm, map, plan, warnings, out var entryModified, stripDebugInfo);
                                    if (entryModified)
                                    {
                                        var wrapped = new byte[4 + rewrittenBaml.Length];
                                        BinaryPrimitives.WriteInt32LittleEndian(wrapped, rewrittenBaml.Length);
                                        Buffer.BlockCopy(rewrittenBaml, 0, wrapped, 4, rewrittenBaml.Length);
                                        resData = wrapped;
                                        containerModified = true;
                                        rewrittenCount++;
                                    }
                                }
                                else if (entryName.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase) ||
                                         XbfDocument.IsXbfV2(payloadSpan))
                                {
                                    var xbfBytes = payloadSpan.ToArray();
                                    if (!XbfDocument.TryRewrite(xbfBytes, currentAsm, map, out var rewrittenXbf, out var xbfChanges))
                                    {
                                        warnings.Add($"XBF stream '{resName}/{entryName}' left unchanged (invalid or unsupported XBF v2 payload).");
                                    }
                                    else if (xbfChanges > 0)
                                    {
                                        var wrapped = new byte[4 + rewrittenXbf.Length];
                                        BinaryPrimitives.WriteInt32LittleEndian(wrapped, rewrittenXbf.Length);
                                        Buffer.BlockCopy(rewrittenXbf, 0, wrapped, 4, rewrittenXbf.Length);
                                        resData = wrapped;
                                        containerModified = true;
                                        rewrittenCount++;
                                    }
                                }
                            }
                        }

                        entries.Add((entryName, resType, resData ?? []));
                    }
                }

                if (!containerModified)
                    continue;

                using var writeStream = new MemoryStream();
                using (var writer = new ResourceWriter(writeStream))
                {
                    foreach (var (entryName, resType, resData) in entries)
                        writer.AddResourceData(entryName, resType, resData);

                    writer.Generate();
                }

                module.Resources[i] = new EmbeddedResource(embedded.Name, writeStream.ToArray(), embedded.Attributes);
            }
            catch (Exception ex) when (ex is BadImageFormatException or FormatException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                warnings.Add($"Could not rewrite resource container '{resName}': {ex.Message}");
            }
        }

        return rewrittenCount;
    }

    /// <summary>
    /// Rewrites a single compiled BAML stream in memory. Returns the original array untouched with
    /// <paramref name="modified"/> set to <see langword="false"/> if parsing fails.
    /// </summary>
    public static byte[] RewriteBaml(
        byte[] bamlBytes,
        string currentAssemblySimpleName,
        XamlRenameMap map,
        XamlRewritePlan? plan,
        IList<string> warnings,
        out bool modified,
        bool stripDebugInfo = false)
    {
        ArgumentNullException.ThrowIfNull(bamlBytes);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(warnings);

        modified = false;

        if (!BamlDocument.TryRead(bamlBytes, out var doc, out var err) || doc is null)
        {
            warnings.Add($"BAML stream left unchanged (parse failed): {err ?? "unknown error"}");
            return bamlBytes;
        }

        var assemblies = CollectAssemblyTable(doc);
        var origTypes = CollectTypeTable(doc, assemblies, currentAssemblySimpleName);
        var origAttrs = CollectAttributeTable(doc);
        var origStrings = CollectStringTable(doc);
        var prefixMap = CollectBamlPrefixMap(doc, assemblies, currentAssemblySimpleName);

        string? xClassOldFullName = null;
        var namedElements = CollectNamedElementsFromBaml(doc, origTypes, origAttrs, origStrings);
        foreach (var rec in doc.Records)
        {
            if (rec is BamlDefAttributeRecord def &&
                origStrings.TryGetValue(def.NameId, out var defName) &&
                string.Equals(defName, "Class", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(def.Value))
            {
                xClassOldFullName = XamlRenameMap.NormalizeRuntimeFullName(def.Value);
            }
        }

        if (xClassOldFullName is null)
        {
            var rootElem = doc.Records.OfType<BamlElementStartRecord>().FirstOrDefault();
            if (rootElem is not null && origTypes.TryGetValue(rootElem.TypeId, out var rootType))
                xClassOldFullName = rootType.FullName;
        }

        (string Asm, string FullName)? rootDc = null;
        if (xClassOldFullName is not null &&
            plan is not null &&
            plan.XClassDataContexts.TryGetValue(xClassOldFullName, out var dcSet) &&
            dcSet.Count == 1)
        {
            rootDc = (currentAssemblySimpleName, dcSet.First());
        }

        var scopeStack = new Stack<BamlElementScope>();
        var bindingFrames = new Stack<BamlBindingFrame>();
        var ctorTargetStack = new Stack<CtorTarget>();
        var pendingElementDataType = false;
        var changed = false;

        // Snapshot records because CloneOrUpdateStringInfo may insert cloned StringInfo records.
        var snapshot = doc.Records.ToList();

        foreach (var rec in snapshot)
        {
            switch (rec)
            {
                case BamlTypeInfoRecord typeInfo:
                {
                    var asm = ResolveAssemblyName(assemblies, typeInfo.AssemblyId, currentAssemblySimpleName);
                    if (map.TryResolveType(asm, currentAssemblySimpleName, typeInfo.TypeFullName, out var newFullName) &&
                        !string.Equals(newFullName, typeInfo.TypeFullName, StringComparison.Ordinal))
                    {
                        typeInfo.TypeFullName = newFullName;
                        changed = true;
                    }
                    break;
                }

                case BamlTypeSerializerInfoRecord serializerInfo:
                {
                    var asm = ResolveAssemblyName(assemblies, serializerInfo.AssemblyId, currentAssemblySimpleName);
                    if (map.TryResolveType(asm, currentAssemblySimpleName, serializerInfo.TypeFullName, out var newFullName) &&
                        !string.Equals(newFullName, serializerInfo.TypeFullName, StringComparison.Ordinal))
                    {
                        serializerInfo.TypeFullName = newFullName;
                        changed = true;
                    }
                    break;
                }

                case BamlDefAttributeRecord defAttr:
                {
                    if (origStrings.TryGetValue(defAttr.NameId, out var defName) &&
                        (string.Equals(defName, "Class", StringComparison.Ordinal) ||
                         string.Equals(defName, "Subclass", StringComparison.Ordinal)) &&
                        map.TryResolveType(currentAssemblySimpleName, currentAssemblySimpleName, defAttr.Value, out var newType) &&
                        !string.Equals(newType, defAttr.Value, StringComparison.Ordinal))
                    {
                        defAttr.Value = newType;
                        changed = true;
                    }
                    break;
                }

                case BamlXmlnsPropertyRecord xmlns:
                {
                    if (TryRewriteClrNamespaceUri(xmlns.XmlNamespace, currentAssemblySimpleName, map, out var newUri))
                    {
                        xmlns.XmlNamespace = newUri;
                        changed = true;
                    }
                    break;
                }

                case BamlPIMappingRecord pi:
                {
                    var asm = ResolveAssemblyName(assemblies, pi.AssemblyId, currentAssemblySimpleName);
                    if (map.TryResolveNamespace(asm, pi.ClrNamespace, out var newClrNs) &&
                        !string.Equals(newClrNs, pi.ClrNamespace, StringComparison.Ordinal))
                    {
                        pi.ClrNamespace = newClrNs;
                        changed = true;
                    }

                    if (TryRewriteClrNamespaceUri(pi.XmlNamespace, asm, map, out var newXmlNs))
                    {
                        pi.XmlNamespace = newXmlNs;
                        changed = true;
                    }
                    break;
                }

                case BamlAttributeInfoRecord attrInfo:
                {
                    if (!origTypes.TryGetValue(attrInfo.OwnerTypeId, out var owner))
                        break;

                    if (map.TryResolveProperty(owner.Asm, owner.FullName, attrInfo.Name, out var newProp) &&
                        !string.Equals(newProp, attrInfo.Name, StringComparison.Ordinal))
                    {
                        attrInfo.Name = newProp;
                        changed = true;
                    }
                    else if (map.TryResolveEvent(owner.Asm, owner.FullName, attrInfo.Name, out var newEvent) &&
                             !string.Equals(newEvent, attrInfo.Name, StringComparison.Ordinal))
                    {
                        attrInfo.Name = newEvent;
                        changed = true;
                    }
                    else if (map.TryResolveField(owner.Asm, owner.FullName, attrInfo.Name, out var newField) &&
                             !string.Equals(newField, attrInfo.Name, StringComparison.Ordinal))
                    {
                        attrInfo.Name = newField;
                        changed = true;
                    }
                    break;
                }

                case BamlPropertyCustomRecord propCustom:
                {
                    if (propCustom.TryDecodeDependencyPropertyPayload(out var ownerTypeId, out var propName) &&
                        origTypes.TryGetValue(ownerTypeId, out var owner) &&
                        map.TryResolveProperty(owner.Asm, owner.FullName, propName, out var newProp) &&
                        !string.Equals(newProp, propName, StringComparison.Ordinal))
                    {
                        propCustom.RawData = BamlPropertyCustomRecord.EncodeDependencyPropertyPayload(ownerTypeId, newProp);
                        changed = true;
                    }
                    break;
                }

                case BamlRoutedEventRecord routedEvent:
                {
                    if (xClassOldFullName is not null &&
                        map.TryResolveMethod(currentAssemblySimpleName, xClassOldFullName, routedEvent.Value, out var newHandler) &&
                        !string.Equals(newHandler, routedEvent.Value, StringComparison.Ordinal))
                    {
                        routedEvent.Value = newHandler;
                        changed = true;
                    }
                    break;
                }

                case BamlElementStartRecord elem:
                {
                    var elemType = origTypes.TryGetValue(elem.TypeId, out var t) ? t : default;
                    var isTemplate = IsTemplateElement(elem.TypeId, elemType.FullName);
                    var inheritedDc = isTemplate
                        ? null
                        : (scopeStack.Count > 0 ? scopeStack.Peek().DataContext : rootDc);
                    var isBinding = IsBindingElement(elem.TypeId, elemType.FullName);
                    var isRelativeSource = IsRelativeSourceElement(elem.TypeId, elemType.FullName);
                    scopeStack.Push(new BamlElementScope(elem.TypeId, elemType.Asm ?? string.Empty, elemType.FullName ?? string.Empty, inheritedDc, isBinding, isRelativeSource));
                    if (isBinding)
                        bindingFrames.Push(new BamlBindingFrame(inheritedDc));
                    else if (isRelativeSource && bindingFrames.Count > 0)
                        bindingFrames.Peek().HasRelativeSource = true;
                    break;
                }

                case BamlNamedElementStartRecord named:
                {
                    var elemType = origTypes.TryGetValue(named.TypeId, out var t) ? t : default;
                    var isTemplate = IsTemplateElement(named.TypeId, elemType.FullName);
                    var inheritedDc = isTemplate
                        ? null
                        : (scopeStack.Count > 0 ? scopeStack.Peek().DataContext : rootDc);
                    scopeStack.Push(new BamlElementScope(named.TypeId, elemType.Asm ?? string.Empty, elemType.FullName ?? string.Empty, inheritedDc, IsBinding: false, IsRelativeSource: false));
                    break;
                }

                case BamlElementEndRecord:
                {
                    if (scopeStack.Count > 0)
                    {
                        var closed = scopeStack.Pop();
                        if (closed.IsBinding && bindingFrames.Count > 0)
                        {
                            var frame = bindingFrames.Pop();
                            var elemType = FindHostElementType(scopeStack);
                            var target = ResolveBamlBindingTarget(frame, elemType, namedElements);

                            foreach (var pending in frame.PendingPaths)
                            {
                                switch (pending)
                                {
                                    case BamlPropertyRecord pr when TryRewritePropertyValue("Path", pr.Value, true, target, elemType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newPr):
                                        pr.Value = newPr;
                                        changed = true;
                                        break;
                                    case BamlPropertyWithConverterRecord pc when TryRewritePropertyValue("Path", pc.Value, true, target, elemType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newPc):
                                        pc.Value = newPc;
                                        changed = true;
                                        break;
                                    case BamlPropertyStringReferenceRecord ps when origStrings.TryGetValue(ps.StringId, out var oldPs) &&
                                        TryRewritePropertyValue("Path", oldPs, true, target, elemType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newPs) &&
                                        doc.CloneOrUpdateStringInfo(ps.StringId, newPs, ps, out var newPsId):
                                        ps.StringId = newPsId;
                                        changed = true;
                                        break;
                                    case BamlTextRecord tx when TryRewriteTextValue(tx.Value, true, target, elemType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newTx):
                                        tx.Value = newTx;
                                        changed = true;
                                        break;
                                    case BamlTextWithConverterRecord tc when TryRewriteTextValue(tc.Value, true, target, elemType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newTc):
                                        tc.Value = newTc;
                                        changed = true;
                                        break;
                                    case BamlTextWithIdRecord ti when origStrings.TryGetValue(ti.ValueId, out var oldTi) &&
                                        TryRewriteTextValue(oldTi, true, target, elemType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newTi) &&
                                        doc.CloneOrUpdateStringInfo(ti.ValueId, newTi, ti, out var newTiId):
                                        ti.ValueId = newTiId;
                                        changed = true;
                                        break;
                                }
                            }
                        }
                    }
                    break;
                }

                case BamlPropertyTypeReferenceRecord propType:
                {
                    if (TryGetAttributeInfo(propType.AttributeId, origAttrs, out var attrInfo) &&
                        propType.AttributeId != NameKnownAttributeId)
                    {
                        var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                        if (string.Equals(attrInfo.Name, "DataType", StringComparison.Ordinal) &&
                            scopeStack.Count > 0 &&
                            origTypes.TryGetValue(propType.TypeId, out var dt))
                        {
                            var cur = scopeStack.Pop();
                            scopeStack.Push(cur with { DataContext = dt });
                        }
                        else if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                                 string.Equals(attrInfo.Name, "AncestorType", StringComparison.Ordinal) &&
                                 (origTypes.TryGetValue(propType.TypeId, out var ancDt) ||
                                  TryResolveKnownFrameworkType(propType.TypeId, out ancDt)))
                        {
                            bindingFrames.Peek().AncestorType = ancDt;
                        }
                        else if (curScope.IsBinding && bindingFrames.Count > 0)
                        {
                            if (string.Equals(attrInfo.Name, "Source", StringComparison.Ordinal))
                                bindingFrames.Peek().HasExplicitSource = true;
                            else if (string.Equals(attrInfo.Name, "RelativeSource", StringComparison.Ordinal))
                                bindingFrames.Peek().HasRelativeSource = true;
                        }
                    }
                    break;
                }

                case BamlPropertyWithExtensionRecord propExt:
                {
                    if (propExt.AttributeId == NameKnownAttributeId)
                        break;

                    var hasAttr = TryGetAttributeInfo(propExt.AttributeId, origAttrs, out var attrInfo);
                    var attrName = hasAttr ? attrInfo.Name : string.Empty;
                    var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;

                    if (propExt.IsTypeValue)
                    {
                        if (string.Equals(attrName, "DataType", StringComparison.Ordinal) &&
                            scopeStack.Count > 0 &&
                            origTypes.TryGetValue(propExt.ValueId, out var dt))
                        {
                            var cur = scopeStack.Pop();
                            scopeStack.Push(cur with { DataContext = dt });
                        }
                        else if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "AncestorType", StringComparison.Ordinal) &&
                                 (origTypes.TryGetValue(propExt.ValueId, out var ancDt) ||
                                  TryResolveKnownFrameworkType(propExt.ValueId, out ancDt)))
                        {
                            bindingFrames.Peek().AncestorType = ancDt;
                        }
                        else if (curScope.IsBinding && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "Source", StringComparison.Ordinal))
                        {
                            bindingFrames.Peek().HasExplicitSource = true;
                        }
                        break;
                    }

                    if (propExt.IsStaticValue)
                    {
                        if (curScope.IsBinding && bindingFrames.Count > 0)
                        {
                            if (string.Equals(attrName, "Source", StringComparison.Ordinal))
                            {
                                bindingFrames.Peek().HasExplicitSource = true;
                            }
                            else if (string.Equals(attrName, "RelativeSource", StringComparison.Ordinal))
                            {
                                bindingFrames.Peek().HasRelativeSource = true;
                                if (origAttrs.TryGetValue(propExt.ValueId, out var rsStatic) &&
                                    IsRelativeSourceSelfToken(rsStatic.Name))
                                {
                                    bindingFrames.Peek().RelativeSelf = true;
                                }
                            }
                        }
                        else if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "Mode", StringComparison.Ordinal) &&
                                 origAttrs.TryGetValue(propExt.ValueId, out var modeStatic) &&
                                 IsRelativeSourceSelfToken(modeStatic.Name))
                        {
                            bindingFrames.Peek().RelativeSelf = true;
                        }
                        break;
                    }

                    if (propExt.ValueId >= 0 && origStrings.TryGetValue(propExt.ValueId, out var extVal))
                    {
                        if (curScope.IsRelativeSource && bindingFrames.Count > 0 &&
                            string.Equals(attrName, "AncestorType", StringComparison.Ordinal) &&
                            TryResolveTypeReference(extVal, currentAssemblySimpleName, prefixMap, out var ancAsm, out var ancFull, map.ContainsKnownType))
                        {
                            bindingFrames.Peek().AncestorType = (ancAsm, ancFull);
                        }
                        else if (curScope.IsBinding && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "Source", StringComparison.Ordinal))
                        {
                            bindingFrames.Peek().HasExplicitSource = true;
                        }
                        else if (curScope.IsBinding && bindingFrames.Count > 0 &&
                                 string.Equals(attrName, "RelativeSource", StringComparison.Ordinal))
                        {
                            var frame = bindingFrames.Peek();
                            frame.HasRelativeSource = true;
                            if (TryParseRelativeSource(extVal, currentAssemblySimpleName, prefixMap, out var isSelf, out var anc, map.ContainsKnownType))
                            {
                                frame.RelativeSelf = isSelf;
                                frame.AncestorType = anc;
                            }
                        }

                        string? rewritten = null;
                        if (propExt.ExtensionTypeId == TypeExtensionKnownId &&
                            TryRewriteTypeToken(extVal, currentAssemblySimpleName, map, prefixMap, out var newTypeToken))
                        {
                            rewritten = newTypeToken;
                        }
                        else if (propExt.ExtensionTypeId == StaticExtensionKnownId &&
                                 TryRewriteStaticMemberToken(extVal, currentAssemblySimpleName, map, prefixMap, out var newStaticToken))
                        {
                            rewritten = newStaticToken;
                        }

                        if (rewritten is not null && !string.Equals(rewritten, extVal, StringComparison.Ordinal) &&
                            doc.CloneOrUpdateStringInfo(propExt.ValueId, rewritten, propExt, out var newStrId))
                        {
                            propExt.ValueId = newStrId;
                            changed = true;
                        }
                    }
                    break;
                }

                case BamlPropertyWithStaticResourceIdRecord propStaticRes:
                {
                    if (scopeStack.Count > 0 && scopeStack.Peek().IsBinding && bindingFrames.Count > 0 &&
                        TryGetAttributeInfo(propStaticRes.AttributeId, origAttrs, out var attrInfo))
                    {
                        if (string.Equals(attrInfo.Name, "Source", StringComparison.Ordinal))
                            bindingFrames.Peek().HasExplicitSource = true;
                        else if (string.Equals(attrInfo.Name, "RelativeSource", StringComparison.Ordinal))
                            bindingFrames.Peek().HasRelativeSource = true;
                    }
                    break;
                }

                case BamlPropertyComplexStartRecord propComplex:
                {
                    if (TryGetAttributeInfo(propComplex.AttributeId, origAttrs, out var attrInfo))
                    {
                        if (string.Equals(attrInfo.Name, "DataType", StringComparison.Ordinal))
                            pendingElementDataType = true;

                        if (scopeStack.Count > 0 && scopeStack.Peek().IsBinding && bindingFrames.Count > 0)
                        {
                            if (string.Equals(attrInfo.Name, "Source", StringComparison.Ordinal))
                                bindingFrames.Peek().HasExplicitSource = true;
                            else if (string.Equals(attrInfo.Name, "RelativeSource", StringComparison.Ordinal))
                                bindingFrames.Peek().HasRelativeSource = true;
                        }
                    }
                    break;
                }

                case BamlPropertyComplexEndRecord:
                    pendingElementDataType = false;
                    break;

                case BamlPropertyRecord prop:
                {
                    if (prop.AttributeId == NameKnownAttributeId)
                        break;
                    if (!TryGetAttributeInfo(prop.AttributeId, origAttrs, out var attrInfo))
                        break;

                    // Never rewrite x:Name / RuntimeName values.
                    if (attrInfo.Usage == 3 || string.Equals(attrInfo.Name, "Name", StringComparison.Ordinal))
                        break;

                    if (HandleRewriteBindingPropertyRecord(attrInfo.Name, prop.Value, prop, scopeStack, bindingFrames, currentAssemblySimpleName, map, prefixMap))
                        break;

                    if (string.Equals(attrInfo.Name, "DataType", StringComparison.Ordinal) &&
                        scopeStack.Count > 0 &&
                        TryExtractTypeArg(prop.Value, currentAssemblySimpleName, prefixMap, out var dtAsm, out var dtFull, map.ContainsKnownType))
                    {
                        var cur = scopeStack.Pop();
                        scopeStack.Push(cur with { DataContext = (dtAsm, dtFull) });
                    }

                    var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                    var elemScope = curScope.IsBinding && scopeStack.Count > 1 ? scopeStack.ElementAt(1) : curScope;
                    var elementType = FindHostElementType(scopeStack);

                    if (TryRewritePropertyValue(attrInfo.Name, prop.Value, curScope.IsBinding, elemScope.DataContext, elementType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newVal))
                    {
                        prop.Value = newVal;
                        changed = true;
                    }
                    break;
                }

                case BamlPropertyWithConverterRecord propConv:
                {
                    if (propConv.AttributeId == NameKnownAttributeId)
                        break;
                    if (!TryGetAttributeInfo(propConv.AttributeId, origAttrs, out var attrInfo))
                        break;

                    if (attrInfo.Usage == 3 || string.Equals(attrInfo.Name, "Name", StringComparison.Ordinal))
                        break;

                    if (HandleRewriteBindingPropertyRecord(attrInfo.Name, propConv.Value, propConv, scopeStack, bindingFrames, currentAssemblySimpleName, map, prefixMap))
                        break;

                    if (string.Equals(attrInfo.Name, "DataType", StringComparison.Ordinal) &&
                        scopeStack.Count > 0 &&
                        TryExtractTypeArg(propConv.Value, currentAssemblySimpleName, prefixMap, out var dtAsm, out var dtFull, map.ContainsKnownType))
                    {
                        var cur = scopeStack.Pop();
                        scopeStack.Push(cur with { DataContext = (dtAsm, dtFull) });
                    }

                    var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                    var elemScope = curScope.IsBinding && scopeStack.Count > 1 ? scopeStack.ElementAt(1) : curScope;
                    var elementType = FindHostElementType(scopeStack);

                    if (TryRewritePropertyValue(attrInfo.Name, propConv.Value, curScope.IsBinding, elemScope.DataContext, elementType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newVal))
                    {
                        propConv.Value = newVal;
                        changed = true;
                    }
                    break;
                }

                case BamlPropertyStringReferenceRecord propStr:
                {
                    if (propStr.AttributeId == NameKnownAttributeId)
                        break;
                    if (!TryGetAttributeInfo(propStr.AttributeId, origAttrs, out var attrInfo))
                        break;

                    if (attrInfo.Usage == 3 || string.Equals(attrInfo.Name, "Name", StringComparison.Ordinal))
                        break;

                    if (!origStrings.TryGetValue(propStr.StringId, out var oldVal))
                        break;

                    if (HandleRewriteBindingPropertyRecord(attrInfo.Name, oldVal, propStr, scopeStack, bindingFrames, currentAssemblySimpleName, map, prefixMap))
                        break;

                    if (string.Equals(attrInfo.Name, "DataType", StringComparison.Ordinal) &&
                        scopeStack.Count > 0 &&
                        TryExtractTypeArg(oldVal, currentAssemblySimpleName, prefixMap, out var dtAsm, out var dtFull, map.ContainsKnownType))
                    {
                        var cur = scopeStack.Pop();
                        scopeStack.Push(cur with { DataContext = (dtAsm, dtFull) });
                    }

                    var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                    var elemScope = curScope.IsBinding && scopeStack.Count > 1 ? scopeStack.ElementAt(1) : curScope;
                    var elementType = FindHostElementType(scopeStack);

                    if (TryRewritePropertyValue(attrInfo.Name, oldVal, curScope.IsBinding, elemScope.DataContext, elementType, xClassOldFullName, currentAssemblySimpleName, map, prefixMap, namedElements, out var newVal) &&
                        doc.CloneOrUpdateStringInfo(propStr.StringId, newVal, propStr, out var newStrId))
                    {
                        propStr.StringId = newStrId;
                        changed = true;
                    }
                    break;
                }

                case BamlConstructorParametersStartRecord:
                {
                    var cur = scopeStack.Count > 0 ? scopeStack.Peek() : default;
                    ctorTargetStack.Push(
                        cur.IsBinding ? CtorTarget.Binding :
                        cur.IsRelativeSource ? CtorTarget.RelativeSource :
                        CtorTarget.None);
                    break;
                }

                case BamlConstructorParametersEndRecord:
                    if (ctorTargetStack.Count > 0)
                        ctorTargetStack.Pop();
                    break;

                case BamlTextRecord txt:
                {
                    var ctorTarget = ctorTargetStack.Count > 0 ? ctorTargetStack.Peek() : CtorTarget.None;
                    if (ctorTarget == CtorTarget.Binding && bindingFrames.Count > 0)
                    {
                        bindingFrames.Peek().PendingPaths.Add(txt);
                        break;
                    }
                    if (ctorTarget == CtorTarget.RelativeSource && bindingFrames.Count > 0)
                    {
                        if (IsRelativeSourceSelfToken(txt.Value))
                            bindingFrames.Peek().RelativeSelf = true;
                        break;
                    }
                    if (pendingElementDataType && scopeStack.Count > 0 &&
                        TryResolveTypeReference(txt.Value, currentAssemblySimpleName, prefixMap, out var dtAsm, out var dtFullName, map.ContainsKnownType))
                    {
                        var cur = scopeStack.Pop();
                        scopeStack.Push(cur with { DataContext = (dtAsm, dtFullName) });
                    }
                    break;
                }

                case BamlTextWithConverterRecord txtConv:
                {
                    var ctorTarget = ctorTargetStack.Count > 0 ? ctorTargetStack.Peek() : CtorTarget.None;
                    if (ctorTarget == CtorTarget.Binding && bindingFrames.Count > 0)
                    {
                        bindingFrames.Peek().PendingPaths.Add(txtConv);
                        break;
                    }
                    if (ctorTarget == CtorTarget.RelativeSource && bindingFrames.Count > 0)
                    {
                        if (IsRelativeSourceSelfToken(txtConv.Value))
                            bindingFrames.Peek().RelativeSelf = true;
                        break;
                    }
                    break;
                }

                case BamlTextWithIdRecord txtId:
                {
                    var ctorTarget = ctorTargetStack.Count > 0 ? ctorTargetStack.Peek() : CtorTarget.None;
                    if (ctorTarget == CtorTarget.Binding && bindingFrames.Count > 0)
                    {
                        bindingFrames.Peek().PendingPaths.Add(txtId);
                        break;
                    }
                    if (ctorTarget == CtorTarget.RelativeSource && bindingFrames.Count > 0 &&
                        origStrings.TryGetValue(txtId.ValueId, out var rsVal))
                    {
                        if (IsRelativeSourceSelfToken(rsVal))
                            bindingFrames.Peek().RelativeSelf = true;
                        break;
                    }
                    break;
                }
            }
        }

        if (stripDebugInfo && StripBamlLineRecords(doc))
            changed = true;

        if (!changed)
            return bamlBytes;

        modified = true;
        return doc.Write();
    }

    private static bool StripBamlLineRecords(BamlDocument doc)
    {
        var records = doc.Records;
        var clearedDebugFlag = false;
        for (var i = 0; i < records.Count; i++)
        {
            if (records[i] is BamlDocumentStartRecord start && start.DebugBaml)
            {
                start.DebugBaml = false;
                clearedDebugFlag = true;
            }
        }

        var hasLineRecords = false;
        for (var i = 0; i < records.Count; i++)
        {
            if (IsBamlLineRecord(records[i]))
            {
                hasLineRecords = true;
                break;
            }
        }

        if (!hasLineRecords)
            return clearedDebugFlag;

        BamlRecord? NextNonLineRecord(BamlRecord? target)
        {
            if (target is null || !IsBamlLineRecord(target))
                return target;

            var idx = records.IndexOf(target);
            if (idx < 0)
                return null;

            for (var j = idx + 1; j < records.Count; j++)
            {
                if (!IsBamlLineRecord(records[j]))
                    return records[j];
            }

            return null;
        }

        foreach (var rec in records)
        {
            if (rec is not BamlDeferableContentStartRecord defer)
                continue;

            if (defer.EndBoundaryRecord is not null && IsBamlLineRecord(defer.EndBoundaryRecord))
            {
                var replacement = NextNonLineRecord(defer.EndBoundaryRecord);
                defer.EndBoundaryRecord = replacement;
                if (replacement is null)
                    defer.EndBoundaryIsDocumentEnd = true;
            }

            if (defer.ValuesStartRecord is not null && IsBamlLineRecord(defer.ValuesStartRecord))
                defer.ValuesStartRecord = NextNonLineRecord(defer.ValuesStartRecord);

            foreach (var key in defer.Keys)
            {
                if (key.TargetValueRecord is not null && IsBamlLineRecord(key.TargetValueRecord))
                    key.TargetValueRecord = NextNonLineRecord(key.TargetValueRecord);
            }
        }

        var removed = 0;
        for (var i = records.Count - 1; i >= 0; i--)
        {
            if (IsBamlLineRecord(records[i]))
            {
                records.RemoveAt(i);
                removed++;
            }
        }

        return removed > 0 || clearedDebugFlag;
    }

    private static bool IsBamlLineRecord(BamlRecord record) =>
        record is BamlLineNumberAndPositionRecord or BamlLinePositionRecord;

    /// <summary>
    /// Rewrites embedded <c>.xaml</c> resources in <paramref name="module"/> using safe XML
    /// parsing (<see cref="DtdProcessing.Prohibit"/> and <c>XmlResolver = null</c>).
    /// Malformed or DTD-bearing resources are left untouched and reported via <paramref name="warnings"/>.
    /// </summary>
    public static int RewriteEmbeddedXamlResources(
        ModuleDef module,
        XamlRenameMap map,
        IList<string> warnings,
        XamlRewritePlan? plan = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(warnings);

        var currentAsm = module.Assembly?.Name?.String ?? string.Empty;
        var rewrittenCount = 0;

        for (var i = 0; i < module.Resources.Count; i++)
        {
            if (module.Resources[i] is not EmbeddedResource embedded)
                continue;

            var resName = embedded.Name?.String;
            if (string.IsNullOrEmpty(resName) ||
                !resName.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rawBytes = embedded.CreateReader().ToArray();
            XDocument xdoc;
            try
            {
                xdoc = LoadXmlSafely(rawBytes);
            }
            catch (Exception ex) when (ex is XmlException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                warnings.Add($"Embedded XAML resource '{resName}' left unchanged (parse failed): {ex.Message}");
                continue;
            }

            if (xdoc.Root is null)
                continue;

            var hasBom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
            var rootPrefixMap = BuildXmlPrefixMap(xdoc.Root, currentAsm, parentMap: null);
            var namedElements = new Dictionary<string, (string Asm, string FullName)>(StringComparer.Ordinal);
            CollectNamedElementsFromXml(xdoc.Root, currentAsm, rootPrefixMap, namedElements, map.ContainsKnownType);

            var xClassRaw = GetXAttribute(xdoc.Root, "Class")?.Value;
            var xClassOld = !string.IsNullOrWhiteSpace(xClassRaw)
                ? XamlRenameMap.NormalizeRuntimeFullName(xClassRaw)
                : null;

            (string Asm, string FullName)? rootDc = null;
            if (xClassOld is not null &&
                plan is not null &&
                plan.XClassDataContexts.TryGetValue(xClassOld, out var dcSet) &&
                dcSet.Count == 1)
            {
                rootDc = (currentAsm, dcSet.First());
            }

            var changed = false;
            RewriteXmlElementRecursive(
                xdoc.Root,
                currentAsm,
                xClassOld,
                rootDc,
                namedElements,
                parentPrefixMap: null,
                parentUriRewrites: null,
                parentUriToPrefix: null,
                map,
                ref changed);

            if (!changed)
                continue;

            var settings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasBom),
                OmitXmlDeclaration = xdoc.Declaration is null,
                Indent = false
            };

            using var ms = new MemoryStream();
            using (var writer = XmlWriter.Create(ms, settings))
                xdoc.Save(writer);

            module.Resources[i] = new EmbeddedResource(embedded.Name, ms.ToArray(), embedded.Attributes);
            rewrittenCount++;
        }

        rewrittenCount += RewriteEmbeddedXbfResources(module, map, warnings);
        return rewrittenCount;
    }

    /// <summary>
    /// Rewrites standalone embedded WinUI / UWP <c>.xbf</c> v2 resources in <paramref name="module"/>
    /// (matched by <c>.xbf</c> extension or <see cref="XbfDocument.IsXbfV2"/> header magic).
    /// Malformed or non-v2 payloads are left untouched and reported via <paramref name="warnings"/>.
    /// </summary>
    public static int RewriteEmbeddedXbfResources(
        ModuleDef module,
        XamlRenameMap map,
        IList<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(warnings);

        var currentAsm = module.Assembly?.Name?.String ?? string.Empty;
        var rewrittenCount = 0;

        for (var i = 0; i < module.Resources.Count; i++)
        {
            if (module.Resources[i] is not EmbeddedResource embedded)
                continue;

            var resName = embedded.Name?.String ?? string.Empty;
            if (resName.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase) ||
                resName.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] rawBytes;
            try
            {
                rawBytes = embedded.CreateReader().ToArray();
            }
            catch (Exception ex) when (ex is BadImageFormatException or FormatException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                if (resName.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"Embedded XBF resource '{resName}' left unchanged (read failed): {ex.Message}");
                continue;
            }

            var isXbfByName = resName.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase);
            if (!isXbfByName && !XbfDocument.IsXbfV2(rawBytes))
                continue;

            if (!XbfDocument.TryRewrite(rawBytes, currentAsm, map, out var rewrittenBytes, out var rewriteCount))
            {
                warnings.Add($"Embedded XBF resource '{resName}' left unchanged (invalid or unsupported XBF v2 payload).");
                continue;
            }

            if (rewriteCount <= 0)
                continue;

            module.Resources[i] = new EmbeddedResource(embedded.Name, rewrittenBytes, embedded.Attributes);
            rewrittenCount++;
        }

        return rewrittenCount;
    }

    /// <summary>
    /// Rewrites loose <c>.xbf</c> v2 files inside <paramref name="directory"/> (recursively)
    /// to stay synchronized with renamed types, namespaces, and properties.
    /// Malformed or non-v2 files are left untouched and optionally reported via <paramref name="warnings"/>.
    /// </summary>
    public static int RewriteLooseXbfDirectory(
        string directory,
        string currentAssemblySimpleName,
        XamlRenameMap renameMap,
        IList<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(renameMap);

        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return 0;

        var rewrittenFiles = 0;
        foreach (var filePath in Directory.EnumerateFiles(directory, "*.xbf", SearchOption.AllDirectories))
        {
            byte[] rawBytes;
            try
            {
                rawBytes = File.ReadAllBytes(filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings?.Add($"Loose XBF file '{filePath}' left unchanged (read failed): {ex.Message}");
                continue;
            }

            if (!XbfDocument.TryRewrite(rawBytes, currentAssemblySimpleName, renameMap, out var rewrittenBytes, out var rewriteCount))
            {
                warnings?.Add($"Loose XBF file '{filePath}' left unchanged (invalid or unsupported XBF v2 payload).");
                continue;
            }

            if (rewriteCount <= 0)
                continue;

            File.WriteAllBytes(filePath, rewrittenBytes);
            rewrittenFiles++;
        }

        return rewrittenFiles;
    }

    /// <summary>
    /// Updates <c>[assembly: XmlnsDefinitionAttribute(xmlNamespace, clrNamespace)]</c> declarations
    /// when their target CLR namespace is renamed in <paramref name="map"/>.
    /// </summary>
    public static int RewriteXmlnsDefinitionAttributes(ModuleDef module, XamlRenameMap map)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(map);

        var currentAsm = module.Assembly?.Name?.String ?? string.Empty;
        var count = 0;

        if (module.Assembly is not null)
            count += RewriteXmlnsDefinitionsOnList(module.Assembly.CustomAttributes, currentAsm, map);

        count += RewriteXmlnsDefinitionsOnList(module.CustomAttributes, currentAsm, map);
        return count;
    }

    private static int RewriteXmlnsDefinitionsOnList(CustomAttributeCollection attrs, string currentAsm, XamlRenameMap map)
    {
        var count = 0;
        foreach (var attr in attrs)
        {
            var typeName = attr.TypeFullName;
            if (!string.Equals(typeName, "System.Windows.Markup.XmlnsDefinitionAttribute", StringComparison.Ordinal) &&
                !typeName.EndsWith(".XmlnsDefinitionAttribute", StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Count < 2)
                continue;

            var clrNsArg = attr.ConstructorArguments[1];
            var clrNs = clrNsArg.Value switch
            {
                UTF8String u => u.String,
                string s => s,
                _ => null
            };
            if (string.IsNullOrEmpty(clrNs))
                continue;

            var targetAsm = currentAsm;
            foreach (var named in attr.NamedArguments)
            {
                if (string.Equals(named.Name?.String, "AssemblyName", StringComparison.Ordinal))
                {
                    var explicitAsm = named.Value switch
                    {
                        UTF8String u => u.String,
                        string s => s,
                        _ => null
                    };
                    if (!string.IsNullOrWhiteSpace(explicitAsm))
                        targetAsm = XamlRenameMap.GetAssemblySimpleName(explicitAsm);
                }
            }

            if (map.TryResolveNamespace(targetAsm, clrNs, out var newClrNs) &&
                !string.Equals(newClrNs, clrNs, StringComparison.Ordinal))
            {
                attr.ConstructorArguments[1] = new CAArgument(clrNsArg.Type, new UTF8String(newClrNs));
                count++;
            }
        }

        return count;
    }

    private static void RewriteXmlElementRecursive(
        XElement element,
        string currentAsm,
        string? xClassOld,
        (string Asm, string FullName)? inheritedDc,
        Dictionary<string, (string Asm, string FullName)> namedElements,
        Dictionary<string, List<(string ClrNs, string AsmName)>>? parentPrefixMap,
        Dictionary<string, string>? parentUriRewrites,
        Dictionary<string, string>? parentUriToPrefix,
        XamlRenameMap map,
        ref bool changed)
    {
        // Use original prefix mappings and URI->prefix lookup before rewriting xmlns declarations.
        var origPrefixMap = BuildXmlPrefixMap(element, currentAsm, parentPrefixMap);
        var origUriToPrefix = BuildXmlUriToPrefixMap(element, parentUriToPrefix);
        var origElemType = ResolveXmlElementType(element, currentAsm, origPrefixMap, origUriToPrefix, map.ContainsKnownType);

        var uriRewrites = parentUriRewrites is not null
            ? new Dictionary<string, string>(parentUriRewrites, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        // Determine updated DataContext before rewriting children.
        var currentDc = IsTemplateXmlElement(element, origElemType) ? null : inheritedDc;
        var dataTypeRaw = element.Attribute("DataType")?.Value ?? GetXAttribute(element, "DataType")?.Value;
        if (!string.IsNullOrWhiteSpace(dataTypeRaw) &&
            TryExtractTypeArg(dataTypeRaw, currentAsm, origPrefixMap, out var dtAsm, out var dtFullName, map.ContainsKnownType))
        {
            currentDc = (dtAsm, dtFullName);
        }

        // Rewrite xmlns / xmlns:prefix clr-namespace: declarations.
        foreach (var attr in element.Attributes().ToList())
        {
            if (!attr.IsNamespaceDeclaration)
                continue;

            var oldUri = attr.Value;
            if (TryRewriteClrNamespaceUri(oldUri, currentAsm, map, out var newUri) &&
                !string.Equals(newUri, oldUri, StringComparison.Ordinal))
            {
                uriRewrites[oldUri] = newUri;
                attr.Value = newUri;
                changed = true;
            }
        }

        // Rewrite element name (type element or property element Owner.Prop / Owner.Event).
        var origElemLocal = element.Name.LocalName;
        var origElemUri = element.Name.NamespaceName;
        var newElemUri = uriRewrites.TryGetValue(origElemUri, out var mappedElemUri) ? mappedElemUri : origElemUri;
        var newElemLocal = origElemLocal;

        var dotIdx = origElemLocal.IndexOf('.');
        if (dotIdx > 0)
        {
            var ownerLocal = origElemLocal[..dotIdx];
            var memberName = origElemLocal[(dotIdx + 1)..];
            var prefix = origElemUri.Length == 0
                ? string.Empty
                : origUriToPrefix.GetValueOrDefault(origElemUri, string.Empty);
            if (TryResolveFromPrefixAndLocal(prefix, ownerLocal, currentAsm, origPrefixMap, out var ownerAsm, out var ownerFullName, map.ContainsKnownType))
            {
                var newOwnerLocal = ownerLocal;
                if (map.TryResolveType(ownerAsm, currentAsm, ownerFullName, out var newOwnerFull))
                    newOwnerLocal = ExtractLocalTypeName(newOwnerFull);

                var newMemberName = memberName;
                if (map.TryResolveProperty(ownerAsm, ownerFullName, memberName, out var newProp))
                    newMemberName = newProp;
                else if (map.TryResolveEvent(ownerAsm, ownerFullName, memberName, out var newEvent))
                    newMemberName = newEvent;

                newElemLocal = $"{newOwnerLocal}.{newMemberName}";
            }
        }
        else if (origElemType is { } et &&
                 map.TryResolveType(et.Asm, currentAsm, et.FullName, out var newElemFull))
        {
            newElemLocal = ExtractLocalTypeName(newElemFull);
        }

        if (!string.Equals(newElemLocal, origElemLocal, StringComparison.Ordinal) ||
            !string.Equals(newElemUri, origElemUri, StringComparison.Ordinal))
        {
            element.Name = XNamespace.Get(newElemUri) + newElemLocal;
            changed = true;
        }

        // Rewrite attributes (x:Class, x:Subclass, attached props/events, plain props/events, values).
        var attrSnapshot = element.Attributes().Where(static a => !a.IsNamespaceDeclaration).ToList();
        var attrsToReplace = new List<(XAttribute Old, XAttribute New)>();

        foreach (var attr in attrSnapshot)
        {
            var origAttrName = attr.Name.LocalName;
            var origAttrUri = attr.Name.NamespaceName;
            var newAttrUri = uriRewrites.TryGetValue(origAttrUri, out var mappedAttrUri) ? mappedAttrUri : origAttrUri;
            var newAttrLocal = origAttrName;
            var isEventAttribute = false;

            if (IsXAttribute(attr, "Class") || IsXAttribute(attr, "Subclass"))
            {
                if (map.TryResolveType(currentAsm, currentAsm, attr.Value, out var newClassFull) &&
                    !string.Equals(newClassFull, attr.Value, StringComparison.Ordinal))
                {
                    attr.Value = newClassFull;
                    changed = true;
                }
                continue;
            }

            if (IsXAttribute(attr, "Name") ||
                (origAttrUri.Length == 0 && string.Equals(origAttrName, "Name", StringComparison.Ordinal)))
            {
                continue;
            }

            var attrDot = origAttrName.IndexOf('.');
            if (attrDot > 0)
            {
                var ownerLocal = origAttrName[..attrDot];
                var memberName = origAttrName[(attrDot + 1)..];
                var attrPrefix = origAttrUri.Length == 0
                    ? string.Empty
                    : origUriToPrefix.GetValueOrDefault(origAttrUri, string.Empty);
                if (TryResolveFromPrefixAndLocal(attrPrefix, ownerLocal, currentAsm, origPrefixMap, out var ownerAsm, out var ownerFullName, map.ContainsKnownType))
                {
                    var newOwnerLocal = ownerLocal;
                    if (map.TryResolveType(ownerAsm, currentAsm, ownerFullName, out var newOwnerFull))
                        newOwnerLocal = ExtractLocalTypeName(newOwnerFull);

                    var newMemberName = memberName;
                    if (map.TryResolveProperty(ownerAsm, ownerFullName, memberName, out var newProp))
                        newMemberName = newProp;
                    else if (map.TryResolveEvent(ownerAsm, ownerFullName, memberName, out var newEvent))
                    {
                        newMemberName = newEvent;
                        isEventAttribute = true;
                    }

                    newAttrLocal = $"{newOwnerLocal}.{newMemberName}";
                }
            }
            else if (origAttrUri.Length == 0 && origElemType is { } ownerType)
            {
                if (map.TryResolveProperty(ownerType.Asm, ownerType.FullName, origAttrName, out var newProp))
                {
                    newAttrLocal = newProp;
                }
                else if (map.TryResolveEvent(ownerType.Asm, ownerType.FullName, origAttrName, out var newEvent))
                {
                    newAttrLocal = newEvent;
                    isEventAttribute = true;
                }
                else if (xClassOld is not null && KnownEventAttributes.Contains(origAttrName))
                {
                    isEventAttribute = true;
                }
            }
            else if (origAttrUri.Length == 0 && xClassOld is not null && KnownEventAttributes.Contains(origAttrName))
            {
                isEventAttribute = true;
            }

            var newValue = attr.Value;
            if (isEventAttribute && xClassOld is not null &&
                map.TryResolveMethod(currentAsm, xClassOld, newValue, out var newHandler) &&
                !string.Equals(newHandler, newValue, StringComparison.Ordinal))
            {
                newValue = newHandler;
                changed = true;
            }
            else if (string.Equals(origAttrName, "TargetType", StringComparison.Ordinal) ||
                     string.Equals(origAttrName, "DataType", StringComparison.Ordinal))
            {
                if (TryRewriteTypeOrExtension(newValue, currentAsm, map, origPrefixMap, out var rewrittenTypeVal))
                {
                    newValue = rewrittenTypeVal;
                    changed = true;
                }
            }
            else if (TryRewritePropertyValue(origAttrName, newValue, isBindingElement: false, currentDc, origElemType, xClassOld, currentAsm, map, origPrefixMap, namedElements, out var rewrittenVal))
            {
                newValue = rewrittenVal;
                changed = true;
            }

            if (!string.Equals(newAttrLocal, origAttrName, StringComparison.Ordinal) ||
                !string.Equals(newAttrUri, origAttrUri, StringComparison.Ordinal))
            {
                attrsToReplace.Add((attr, new XAttribute(XNamespace.Get(newAttrUri) + newAttrLocal, newValue)));
                changed = true;
            }
            else if (!string.Equals(newValue, attr.Value, StringComparison.Ordinal))
            {
                attr.Value = newValue;
            }
        }

        if (attrsToReplace.Count > 0)
        {
            var replaceMap = attrsToReplace.ToDictionary(static p => p.Old, static p => p.New);
            var rebuilt = element.Attributes()
                .Select(a => replaceMap.TryGetValue(a, out var replacement) ? replacement : a)
                .ToList();
            element.ReplaceAttributes(rebuilt);
        }

        foreach (var child in element.Elements().ToList())
        {
            RewriteXmlElementRecursive(
                child,
                currentAsm,
                xClassOld,
                currentDc,
                namedElements,
                origPrefixMap,
                uriRewrites,
                origUriToPrefix,
                map,
                ref changed);
        }
    }

    internal static XDocument LoadXmlSafely(byte[] bytes)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };

        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(ms, settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    internal static Dictionary<short, string> CollectAssemblyTable(BamlDocument doc)
    {
        var map = new Dictionary<short, string>();
        foreach (var rec in doc.Records)
        {
            if (rec is BamlAssemblyInfoRecord asm)
                map[asm.AssemblyId] = XamlRenameMap.GetAssemblySimpleName(asm.AssemblyFullName);
        }

        return map;
    }

    internal static Dictionary<short, (string Asm, string FullName)> CollectTypeTable(
        BamlDocument doc,
        Dictionary<short, string> assemblies,
        string currentAsm)
    {
        var map = new Dictionary<short, (string Asm, string FullName)>();
        foreach (var rec in doc.Records)
        {
            if (rec is BamlTypeInfoRecord t)
            {
                map[t.TypeId] = (
                    ResolveAssemblyName(assemblies, t.AssemblyId, currentAsm),
                    XamlRenameMap.NormalizeRuntimeFullName(t.TypeFullName));
            }
            else if (rec is BamlTypeSerializerInfoRecord ts)
            {
                map[ts.TypeId] = (
                    ResolveAssemblyName(assemblies, ts.AssemblyId, currentAsm),
                    XamlRenameMap.NormalizeRuntimeFullName(ts.TypeFullName));
            }
        }

        return map;
    }

    internal static Dictionary<short, (short OwnerTypeId, string Name, byte Usage)> CollectAttributeTable(BamlDocument doc)
    {
        var map = new Dictionary<short, (short OwnerTypeId, string Name, byte Usage)>();
        foreach (var rec in doc.Records)
        {
            if (rec is BamlAttributeInfoRecord a)
                map[a.AttributeId] = (a.OwnerTypeId, a.Name, a.AttributeUsage);
        }

        return map;
    }

    internal static Dictionary<short, string> CollectStringTable(BamlDocument doc)
    {
        var map = new Dictionary<short, string>();
        foreach (var rec in doc.Records)
        {
            if (rec is BamlStringInfoRecord s)
                map[s.StringId] = s.Value;
        }

        map.TryAdd(NameKnownStringId, "Name");
        map.TryAdd(UidKnownStringId, "Uid");
        return map;
    }

    internal static Dictionary<string, List<(string ClrNs, string AsmName)>> CollectBamlPrefixMap(
        BamlDocument doc,
        Dictionary<short, string> assemblies,
        string currentAsm)
    {
        var map = new Dictionary<string, List<(string ClrNs, string AsmName)>>(StringComparer.Ordinal);
        var uriToTargets = new Dictionary<string, List<(string ClrNs, string AsmName)>>(StringComparer.Ordinal);

        foreach (var rec in doc.Records)
        {
            if (rec is BamlPIMappingRecord pi)
            {
                var asm = ResolveAssemblyName(assemblies, pi.AssemblyId, currentAsm);
                AddTarget(uriToTargets, pi.XmlNamespace, (pi.ClrNamespace, asm));
            }
        }

        foreach (var rec in doc.Records)
        {
            if (rec is not BamlXmlnsPropertyRecord xmlns)
                continue;

            if (TryParseClrNamespace(xmlns.XmlNamespace, out var clrNs, out var asmName, out _))
            {
                AddTarget(map, xmlns.Prefix, (clrNs, asmName ?? currentAsm));
            }
            else if (uriToTargets.TryGetValue(xmlns.XmlNamespace, out var mapped))
            {
                foreach (var target in mapped)
                    AddTarget(map, xmlns.Prefix, target);
            }
        }

        return map;
    }

    internal static Dictionary<string, List<(string ClrNs, string AsmName)>> BuildXmlPrefixMap(
        XElement element,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>>? parentMap)
    {
        var map = new Dictionary<string, List<(string ClrNs, string AsmName)>>(StringComparer.Ordinal);
        if (parentMap is not null)
        {
            foreach (var (k, v) in parentMap)
                map[k] = new List<(string, string)>(v);
        }

        foreach (var attr in element.Attributes())
        {
            if (!attr.IsNamespaceDeclaration)
                continue;

            var prefix = string.Equals(attr.Name.LocalName, "xmlns", StringComparison.Ordinal)
                ? string.Empty
                : attr.Name.LocalName;

            if (TryParseClrNamespace(attr.Value, out var clrNs, out var asmName, out _))
            {
                map[prefix] = [(clrNs, asmName ?? currentAsm)];
            }
        }

        return map;
    }

    internal static void CollectNamedElementsFromXml(
        XElement element,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>>? parentPrefixMap,
        Dictionary<string, (string Asm, string FullName)> namedElements,
        Func<string, string, bool>? isKnownCandidate = null)
    {
        var prefixMap = BuildXmlPrefixMap(element, currentAsm, parentPrefixMap);
        var nameAttr = GetXAttribute(element, "Name")?.Value ?? element.Attribute("Name")?.Value;
        if (!string.IsNullOrWhiteSpace(nameAttr))
        {
            var resolved = ResolveXmlElementType(element, currentAsm, prefixMap, uriToPrefix: null, isKnownCandidate);
            if (resolved is not null)
                namedElements[nameAttr] = resolved.Value;
        }

        foreach (var child in element.Elements())
            CollectNamedElementsFromXml(child, currentAsm, prefixMap, namedElements, isKnownCandidate);
    }

    internal static Dictionary<string, string> BuildXmlUriToPrefixMap(
        XElement element,
        Dictionary<string, string>? parentUriToPrefix)
    {
        var map = parentUriToPrefix is not null
            ? new Dictionary<string, string>(parentUriToPrefix, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var attr in element.Attributes())
        {
            if (!attr.IsNamespaceDeclaration)
                continue;

            var prefix = string.Equals(attr.Name.LocalName, "xmlns", StringComparison.Ordinal)
                ? string.Empty
                : attr.Name.LocalName;

            if (!string.IsNullOrEmpty(attr.Value))
                map[attr.Value] = prefix;
        }

        return map;
    }

    internal static (string Asm, string FullName)? ResolveXmlElementType(
        XElement element,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        Dictionary<string, string>? uriToPrefix = null,
        Func<string, string, bool>? isKnownCandidate = null)
    {
        var localName = element.Name.LocalName;
        if (localName.Contains('.'))
            return null;

        var prefix = element.Name.NamespaceName.Length == 0
            ? string.Empty
            : uriToPrefix is not null
                ? uriToPrefix.GetValueOrDefault(element.Name.NamespaceName, string.Empty)
                : element.GetPrefixOfNamespace(element.Name.Namespace) ?? string.Empty;

        return TryResolveFromPrefixAndLocal(prefix, localName, currentAsm, prefixMap, out var asm, out var fullName, isKnownCandidate)
            ? (asm, fullName)
            : null;
    }

    internal static bool TryParseClrNamespace(
        string xmlNamespace,
        out string clrNamespace,
        out string? assemblyName,
        out string suffix)
    {
        clrNamespace = string.Empty;
        assemblyName = null;
        suffix = string.Empty;

        if (string.IsNullOrEmpty(xmlNamespace) ||
            !xmlNamespace.StartsWith(ClrNamespacePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = xmlNamespace[ClrNamespacePrefix.Length..];
        var semi = rest.IndexOf(';');
        if (semi < 0)
        {
            clrNamespace = rest.Trim();
            return clrNamespace.Length > 0;
        }

        clrNamespace = rest[..semi].Trim();
        if (clrNamespace.Length == 0)
            return false;

        suffix = rest[semi..];
        var asmIdx = suffix.IndexOf(AssemblyQualifier, StringComparison.OrdinalIgnoreCase);
        if (asmIdx >= 0)
        {
            var asmRest = suffix[(asmIdx + AssemblyQualifier.Length)..];
            var nextSemi = asmRest.IndexOf(';');
            assemblyName = XamlRenameMap.GetAssemblySimpleName(nextSemi >= 0 ? asmRest[..nextSemi] : asmRest);
        }

        return true;
    }

    private static bool TryRewriteClrNamespaceUri(
        string xmlNamespace,
        string currentAsm,
        XamlRenameMap map,
        out string rewritten)
    {
        rewritten = xmlNamespace;
        if (!TryParseClrNamespace(xmlNamespace, out var clrNs, out var explicitAsm, out var suffix))
            return false;

        var targetAsm = string.IsNullOrEmpty(explicitAsm) ? currentAsm : explicitAsm;
        if (!map.TryResolveNamespace(targetAsm, clrNs, out var newClrNs) ||
            string.Equals(newClrNs, clrNs, StringComparison.Ordinal))
        {
            return false;
        }

        rewritten = $"{ClrNamespacePrefix}{newClrNs}{suffix}";
        return true;
    }

    internal static bool TryResolveTypeReference(
        string token,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out string asmName,
        out string fullName,
        Func<string, string, bool>? isKnownCandidate = null)
    {
        var trimmed = token.Trim();
        var colon = trimmed.IndexOf(':');
        if (colon >= 0)
        {
            var prefix = trimmed[..colon].Trim();
            var local = trimmed[(colon + 1)..].Trim();
            return TryResolveFromPrefixAndLocal(prefix, local, currentAsm, prefixMap, out asmName, out fullName, isKnownCandidate);
        }

        return TryResolveFromPrefixAndLocal(string.Empty, trimmed, currentAsm, prefixMap, out asmName, out fullName, isKnownCandidate);
    }

    internal static bool TryExtractTypeArg(
        string rawValue,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out string asmName,
        out string fullName,
        Func<string, string, bool>? isKnownCandidate = null)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal) && !trimmed.StartsWith("{}", StringComparison.Ordinal))
        {
            if (TryParseMarkupExtension(trimmed, out var extName, out var posArgs, out var namedArgs) &&
                (string.Equals(extName, "x:Type", StringComparison.Ordinal) ||
                 string.Equals(extName, "Type", StringComparison.Ordinal)))
            {
                var arg = namedArgs.TryGetValue("TypeName", out var tn)
                    ? tn
                    : posArgs.Count > 0 ? posArgs[0] : null;
                if (!string.IsNullOrWhiteSpace(arg))
                    return TryResolveTypeReference(arg, currentAsm, prefixMap, out asmName, out fullName, isKnownCandidate);
            }

            asmName = string.Empty;
            fullName = string.Empty;
            return false;
        }

        return TryResolveTypeReference(trimmed, currentAsm, prefixMap, out asmName, out fullName, isKnownCandidate);
    }

    private static readonly HashSet<string> KnownEventAttributes = new(StringComparer.Ordinal)
    {
        "Click", "Loaded", "Unloaded", "Initialized", "Activated", "Deactivated",
        "Closing", "Closed", "SizeChanged", "LayoutUpdated", "GotFocus", "LostFocus",
        "KeyDown", "KeyUp", "PreviewKeyDown", "PreviewKeyUp", "TextChanged",
        "SelectionChanged", "Checked", "Unchecked", "Indeterminate", "ValueChanged",
        "ScrollChanged", "MouseDown", "MouseUp", "MouseMove", "MouseEnter", "MouseLeave",
        "MouseDoubleClick", "PreviewMouseDown", "PreviewMouseUp", "DragEnter", "DragOver",
        "DragLeave", "Drop", "Expanded", "Collapsed", "Selected", "Unselected",
        "Toggled", "RequestNavigate", "ContextMenuOpening", "ToolTipOpening", "Startup", "Exit"
    };

    private static bool TryRewriteTypeOrExtension(
        string value,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out string rewritten)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith("{}", StringComparison.Ordinal))
        {
            rewritten = value;
            return false;
        }

        if (trimmed.StartsWith("{", StringComparison.Ordinal))
            return TryRewriteMarkupExtension(value, bindingTarget: null, elementType: null, xClassOld: null, currentAsm, map, prefixMap, namedElements: null, out rewritten);

        return TryRewriteTypeToken(value, currentAsm, map, prefixMap, out rewritten);
    }

    private static bool TryRewritePropertyValue(
        string attrName,
        string value,
        bool isBindingElement,
        (string Asm, string FullName)? bindingTarget,
        (string Asm, string FullName)? elementType,
        string? xClassOld,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        Dictionary<string, (string Asm, string FullName)>? namedElements,
        out string rewritten)
    {
        rewritten = value;
        if (string.IsNullOrEmpty(value) || value.StartsWith("{}", StringComparison.Ordinal))
            return false;

        if (value.TrimStart().StartsWith("{", StringComparison.Ordinal))
            return TryRewriteMarkupExtension(value, bindingTarget, elementType, xClassOld, currentAsm, map, prefixMap, namedElements, out rewritten);

        if ((isBindingElement && string.Equals(attrName, "Path", StringComparison.Ordinal)) && bindingTarget is { } bt)
            return TryRewriteBindingPath(value, bt.Asm, bt.FullName, currentAsm, map, prefixMap, out rewritten);

        if (string.Equals(attrName, "TargetType", StringComparison.Ordinal) ||
            string.Equals(attrName, "DataType", StringComparison.Ordinal))
        {
            return TryRewriteTypeToken(value, currentAsm, map, prefixMap, out rewritten);
        }

        if (string.Equals(attrName, "Property", StringComparison.Ordinal) && value.Contains('.'))
            return TryRewriteStaticMemberToken(value, currentAsm, map, prefixMap, out rewritten);

        return false;
    }

    private static bool TryRewriteTextValue(
        string value,
        bool inBindingCtor,
        (string Asm, string FullName)? bindingTarget,
        (string Asm, string FullName)? elementType,
        string? xClassOld,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        Dictionary<string, (string Asm, string FullName)>? namedElements,
        out string rewritten)
    {
        rewritten = value;
        if (!inBindingCtor || string.IsNullOrEmpty(value) || value.StartsWith("{}", StringComparison.Ordinal))
            return false;

        if (value.TrimStart().StartsWith("{", StringComparison.Ordinal))
            return TryRewriteMarkupExtension(value, bindingTarget, elementType, xClassOld, currentAsm, map, prefixMap, namedElements, out rewritten);

        if (bindingTarget is { } bt)
            return TryRewriteBindingPath(value, bt.Asm, bt.FullName, currentAsm, map, prefixMap, out rewritten);

        return false;
    }

    private static bool TryRewriteTypeToken(
        string token,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out string rewritten)
    {
        rewritten = token;
        var trimmed = token.Trim();
        var colon = trimmed.IndexOf(':');
        var prefix = colon >= 0 ? trimmed[..colon].Trim() : string.Empty;
        var local = colon >= 0 ? trimmed[(colon + 1)..].Trim() : trimmed;

        foreach (var (asmName, oldFullName) in EnumeratePrefixCandidates(prefix, local, currentAsm, prefixMap))
        {
            if (map.TryResolveType(asmName, currentAsm, oldFullName, out var newFullName))
            {
                var newLocal = ExtractLocalTypeName(newFullName);
                rewritten = colon >= 0 ? $"{prefix}:{newLocal}" : newLocal;
                return !string.Equals(rewritten, token, StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static bool TryRewriteStaticMemberToken(
        string token,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out string rewritten)
    {
        rewritten = token;
        var trimmed = token.Trim();
        var lastDot = trimmed.LastIndexOf('.');
        if (lastDot <= 0 || lastDot >= trimmed.Length - 1)
            return false;

        var ownerToken = trimmed[..lastDot].Trim();
        var memberName = trimmed[(lastDot + 1)..].Trim();
        var colon = ownerToken.IndexOf(':');
        var prefix = colon >= 0 ? ownerToken[..colon].Trim() : string.Empty;
        var ownerLocal = colon >= 0 ? ownerToken[(colon + 1)..].Trim() : ownerToken;

        foreach (var (asmName, oldOwnerFullName) in EnumeratePrefixCandidates(prefix, ownerLocal, currentAsm, prefixMap))
        {
            var newOwnerLocal = ownerLocal;
            var ownerRenamed = map.TryResolveType(asmName, currentAsm, oldOwnerFullName, out var newOwnerFull);
            if (ownerRenamed)
                newOwnerLocal = ExtractLocalTypeName(newOwnerFull);

            var newMemberName = memberName;
            var memberRenamed = false;
            if (map.TryResolveProperty(asmName, oldOwnerFullName, memberName, out var newProp))
            {
                newMemberName = newProp;
                memberRenamed = true;
            }
            else if (map.TryResolveField(asmName, oldOwnerFullName, memberName, out var newField))
            {
                newMemberName = newField;
                memberRenamed = true;
            }
            else if (map.TryResolveEvent(asmName, oldOwnerFullName, memberName, out var newEvent))
            {
                newMemberName = newEvent;
                memberRenamed = true;
            }

            if (ownerRenamed || memberRenamed)
            {
                var newOwnerToken = colon >= 0 ? $"{prefix}:{newOwnerLocal}" : newOwnerLocal;
                rewritten = $"{newOwnerToken}.{newMemberName}";
                return !string.Equals(rewritten, token, StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static bool TryRewriteMarkupExtension(
        string expression,
        (string Asm, string FullName)? bindingTarget,
        (string Asm, string FullName)? elementType,
        string? xClassOld,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        Dictionary<string, (string Asm, string FullName)>? namedElements,
        out string rewritten)
    {
        rewritten = expression;
        if (!TryParseMarkupExtension(expression, out var extName, out var posArgs, out var namedArgs))
            return false;

        var changed = false;

        if (string.Equals(extName, "x:Type", StringComparison.Ordinal) ||
            string.Equals(extName, "Type", StringComparison.Ordinal))
        {
            if (namedArgs.TryGetValue("TypeName", out var tn) &&
                TryRewriteTypeToken(tn, currentAsm, map, prefixMap, out var newTn))
            {
                namedArgs["TypeName"] = newTn;
                changed = true;
            }
            else if (posArgs.Count > 0 &&
                     TryRewriteTypeToken(posArgs[0], currentAsm, map, prefixMap, out var newPos))
            {
                posArgs[0] = newPos;
                changed = true;
            }
        }
        else if (string.Equals(extName, "x:Static", StringComparison.Ordinal) ||
                 string.Equals(extName, "Static", StringComparison.Ordinal))
        {
            if (namedArgs.TryGetValue("Member", out var mem) &&
                TryRewriteStaticMemberToken(mem, currentAsm, map, prefixMap, out var newMem))
            {
                namedArgs["Member"] = newMem;
                changed = true;
            }
            else if (posArgs.Count > 0 &&
                     TryRewriteStaticMemberToken(posArgs[0], currentAsm, map, prefixMap, out var newPos))
            {
                posArgs[0] = newPos;
                changed = true;
            }
        }
        else if (string.Equals(extName, "Binding", StringComparison.Ordinal) ||
                 string.Equals(extName, "x:Bind", StringComparison.Ordinal) ||
                 string.Equals(extName, "Bind", StringComparison.Ordinal))
        {
            var isXBind = !string.Equals(extName, "Binding", StringComparison.Ordinal);
            (string Asm, string FullName)? target = bindingTarget;
            if (isXBind && target is null && xClassOld is not null)
            {
                target = (currentAsm, xClassOld);
            }
            else if (!isXBind)
            {
                if (namedArgs.ContainsKey("Source"))
                {
                    target = null;
                }
                else if (namedArgs.TryGetValue("RelativeSource", out var relExpr))
                {
                    if (TryParseRelativeSource(relExpr, currentAsm, prefixMap, out var relSelf, out var anc, map.ContainsKnownType))
                        target = relSelf ? elementType : anc;
                    else
                        target = null;
                }
                else if (namedArgs.TryGetValue("ElementName", out var elemName))
                {
                    target = namedElements is not null && namedElements.TryGetValue(elemName, out var named)
                        ? named
                        : null;
                }
            }

            if (target is { } bt)
            {
                if (namedArgs.TryGetValue("Path", out var pVal) &&
                    TryRewriteBindingPath(pVal, bt.Asm, bt.FullName, currentAsm, map, prefixMap, out var newP))
                {
                    namedArgs["Path"] = newP;
                    changed = true;
                }
                else if (posArgs.Count > 0 &&
                         !posArgs[0].TrimStart().StartsWith("{", StringComparison.Ordinal) &&
                         TryRewriteBindingPath(posArgs[0], bt.Asm, bt.FullName, currentAsm, map, prefixMap, out var newPosP))
                {
                    posArgs[0] = newPosP;
                    changed = true;
                }
            }
        }

        // Recursively rewrite nested markup extensions in all positional and named arguments.
        for (var i = 0; i < posArgs.Count; i++)
        {
            if (posArgs[i].TrimStart().StartsWith("{", StringComparison.Ordinal) &&
                !posArgs[i].StartsWith("{}", StringComparison.Ordinal) &&
                TryRewriteMarkupExtension(posArgs[i], bindingTarget, elementType, xClassOld, currentAsm, map, prefixMap, namedElements, out var newNested))
            {
                posArgs[i] = newNested;
                changed = true;
            }
        }

        foreach (var key in namedArgs.Keys.ToList())
        {
            var argVal = namedArgs[key];
            if (argVal.TrimStart().StartsWith("{", StringComparison.Ordinal) &&
                !argVal.StartsWith("{}", StringComparison.Ordinal) &&
                TryRewriteMarkupExtension(argVal, bindingTarget, elementType, xClassOld, currentAsm, map, prefixMap, namedElements, out var newNested))
            {
                namedArgs[key] = newNested;
                changed = true;
            }
        }

        if (!changed)
            return false;

        var parts = new List<string>(posArgs.Count + namedArgs.Count);
        parts.AddRange(posArgs);
        foreach (var (k, v) in namedArgs)
            parts.Add($"{k}={v}");

        rewritten = parts.Count == 0 ? $"{{{extName}}}" : $"{{{extName} {string.Join(", ", parts)}}}";
        return true;
    }

    private static bool TryRewriteBindingPath(
        string path,
        string targetAsm,
        string targetOldFullName,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out string rewritten)
    {
        rewritten = path;
        var trimmed = path.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, ".", StringComparison.Ordinal))
            return false;

        var segments = SplitBindingPathSegments(trimmed);
        if (segments.Count == 0)
            return false;

        var curAsm = targetAsm;
        var curType = targetOldFullName;
        var changed = false;
        var canContinue = true;
        var rebuilt = new List<string>(segments.Count);

        foreach (var seg in segments)
        {
            if (!canContinue)
            {
                rebuilt.Add(seg.Raw);
                continue;
            }

            if (seg.IsAttached)
            {
                if (TryResolveTypeReference(seg.AttachedOwnerToken!, currentAsm, prefixMap, out var ownerAsm, out var ownerFullName, map.ContainsKnownType))
                {
                    var colon = seg.AttachedOwnerToken!.IndexOf(':');
                    var prefix = colon >= 0 ? seg.AttachedOwnerToken[..colon].Trim() : string.Empty;
                    var ownerLocal = colon >= 0 ? seg.AttachedOwnerToken[(colon + 1)..].Trim() : seg.AttachedOwnerToken;
                    var newOwnerLocal = map.TryResolveType(ownerAsm, currentAsm, ownerFullName, out var newOwnerFull)
                        ? ExtractLocalTypeName(newOwnerFull)
                        : ownerLocal;
                    var newProp = map.TryResolveProperty(ownerAsm, ownerFullName, seg.PropertyName, out var rp)
                        ? rp
                        : seg.PropertyName;
                    var newOwnerToken = colon >= 0 ? $"{prefix}:{newOwnerLocal}" : newOwnerLocal;
                    var newSeg = $"({newOwnerToken}.{newProp}){seg.IndexerSuffix}";
                    if (!string.Equals(newSeg, seg.Raw, StringComparison.Ordinal))
                        changed = true;
                    rebuilt.Add(newSeg);

                    if (!seg.HasIndexer && map.TryResolvePropertyType(ownerAsm, ownerFullName, seg.PropertyName, out var nextType))
                    {
                        curAsm = nextType.AssemblySimpleName;
                        curType = nextType.OldPropertyTypeFullName;
                    }
                    else
                    {
                        canContinue = false;
                    }
                }
                else
                {
                    rebuilt.Add(seg.Raw);
                    canContinue = false;
                }
                continue;
            }

            var newPropName = map.TryResolveProperty(curAsm, curType, seg.PropertyName, out var renamedProp)
                ? renamedProp
                : seg.PropertyName;
            var formatted = $"{newPropName}{seg.IndexerSuffix}";
            if (!string.Equals(formatted, seg.Raw, StringComparison.Ordinal))
                changed = true;
            rebuilt.Add(formatted);

            if (!seg.HasIndexer && map.TryResolvePropertyType(curAsm, curType, seg.PropertyName, out var nextPropType))
            {
                curAsm = nextPropType.AssemblySimpleName;
                curType = nextPropType.OldPropertyTypeFullName;
            }
            else
            {
                canContinue = false;
            }
        }

        if (!changed)
            return false;

        rewritten = string.Join(".", rebuilt);
        return true;
    }

    internal static bool TryParseRelativeSource(
        string expression,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out bool isSelf,
        out (string Asm, string FullName)? ancestorType,
        Func<string, string, bool>? isKnownCandidate = null)
    {
        isSelf = false;
        ancestorType = null;

        if (!TryParseMarkupExtension(expression, out var extName, out var posArgs, out var namedArgs) ||
            (!string.Equals(extName, "RelativeSource", StringComparison.Ordinal) &&
             !string.Equals(extName, "RelativeSourceExtension", StringComparison.Ordinal)))
        {
            return false;
        }

        var mode = namedArgs.TryGetValue("Mode", out var m)
            ? m
            : posArgs.Count > 0 ? posArgs[0] : string.Empty;

        if (IsRelativeSourceSelfToken(mode))
        {
            isSelf = true;
            return true;
        }

        if (string.Equals(mode.Trim(), "FindAncestor", StringComparison.Ordinal) &&
            namedArgs.TryGetValue("AncestorType", out var ancExpr) &&
            TryExtractTypeArg(ancExpr, currentAsm, prefixMap, out var asm, out var fullName, isKnownCandidate))
        {
            ancestorType = (asm, fullName);
            return true;
        }

        return false;
    }

    internal static bool TryParseMarkupExtension(
        string expression,
        out string extensionName,
        out List<string> positionalArgs,
        out Dictionary<string, string> namedArgs)
    {
        extensionName = string.Empty;
        positionalArgs = [];
        namedArgs = new Dictionary<string, string>(StringComparer.Ordinal);

        var trimmed = expression.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}' || trimmed.StartsWith("{}", StringComparison.Ordinal))
            return false;

        var inner = trimmed[1..^1].Trim();
        if (inner.Length == 0)
            return false;

        var spaceIdx = -1;
        for (var i = 0; i < inner.Length; i++)
        {
            if (char.IsWhiteSpace(inner[i]))
            {
                spaceIdx = i;
                break;
            }
        }

        if (spaceIdx < 0)
        {
            extensionName = inner;
            return true;
        }

        extensionName = inner[..spaceIdx].Trim();
        var argsText = inner[(spaceIdx + 1)..].Trim();
        if (argsText.Length == 0)
            return true;

        var rawArgs = SplitTopLevelArgs(argsText);
        foreach (var rawArg in rawArgs)
        {
            var arg = rawArg.Trim();
            if (arg.Length == 0)
                continue;

            var eqIdx = FindTopLevelEquals(arg);
            if (eqIdx > 0)
            {
                var key = arg[..eqIdx].Trim();
                var val = arg[(eqIdx + 1)..].Trim();
                namedArgs[key] = val;
            }
            else
            {
                positionalArgs.Add(arg);
            }
        }

        return true;
    }

    internal static List<BindingPathSegment> SplitBindingPathSegments(string path)
    {
        var result = new List<BindingPathSegment>();
        var i = 0;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                i++;
                continue;
            }

            var start = i;
            if (path[i] == '(')
            {
                var closeParen = path.IndexOf(')', i);
                if (closeParen < 0)
                    break;

                var attachedBody = path[(i + 1)..closeParen].Trim();
                i = closeParen + 1;
                var idxStart = i;
                var attachedBracketDepth = 0;
                while (i < path.Length && (path[i] != '.' || attachedBracketDepth > 0))
                {
                    if (path[i] == '[')
                        attachedBracketDepth++;
                    else if (path[i] == ']' && attachedBracketDepth > 0)
                        attachedBracketDepth--;
                    i++;
                }
                var suffix = path[idxStart..i];
                var dot = attachedBody.LastIndexOf('.');
                if (dot > 0 && dot < attachedBody.Length - 1)
                {
                    result.Add(new BindingPathSegment(
                        path[start..i],
                        attachedBody[(dot + 1)..].Trim(),
                        IsAttached: true,
                        attachedBody[..dot].Trim(),
                        suffix));
                }
                else
                {
                    result.Add(new BindingPathSegment(path[start..i], attachedBody, IsAttached: false, null, suffix));
                }
                continue;
            }

            var bracketDepth = 0;
            while (i < path.Length && (path[i] != '.' || bracketDepth > 0))
            {
                if (path[i] == '[')
                    bracketDepth++;
                else if (path[i] == ']' && bracketDepth > 0)
                    bracketDepth--;
                i++;
            }

            var raw = path[start..i].Trim();
            if (raw.Length == 0)
                continue;

            var bracket = raw.IndexOf('[');
            if (bracket >= 0)
            {
                result.Add(new BindingPathSegment(raw, raw[..bracket].Trim(), IsAttached: false, null, raw[bracket..]));
            }
            else
            {
                result.Add(new BindingPathSegment(raw, raw, IsAttached: false, null, string.Empty));
            }
        }

        return result;
    }

    internal static bool IsPlainIdentifier(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        if (!(char.IsLetter(text[0]) || text[0] == '_'))
            return false;

        for (var i = 1; i < text.Length; i++)
        {
            var c = text[i];
            if (!(char.IsLetterOrDigit(c) || c == '_'))
                return false;
        }

        return true;
    }

    private static List<string> SplitTopLevelArgs(string text)
    {
        var args = new List<string>();
        var depth = 0;
        var inSingleQuote = false;
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }

            if (inSingleQuote)
                continue;

            if (c == '{')
                depth++;
            else if (c == '}')
                depth--;
            else if (c == ',' && depth == 0)
            {
                args.Add(text[start..i]);
                start = i + 1;
            }
        }

        args.Add(text[start..]);
        return args;
    }

    private static int FindTopLevelEquals(string text)
    {
        var depth = 0;
        var inSingleQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }

            if (inSingleQuote)
                continue;

            if (c == '{')
                depth++;
            else if (c == '}')
                depth--;
            else if (c == '=' && depth == 0)
                return i;
        }

        return -1;
    }

    private static IEnumerable<(string AsmName, string FullName)> EnumeratePrefixCandidates(
        string prefix,
        string localName,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap)
    {
        if (prefixMap.TryGetValue(prefix, out var targets) && targets.Count > 0)
        {
            foreach (var (clrNs, targetAsm) in targets)
            {
                var asmName = string.IsNullOrEmpty(targetAsm) ? currentAsm : targetAsm;
                var fullName = string.IsNullOrEmpty(clrNs)
                    ? XamlRenameMap.NormalizeRuntimeFullName(localName)
                    : XamlRenameMap.NormalizeRuntimeFullName($"{clrNs}.{localName}");
                yield return (asmName, fullName);
            }

            yield break;
        }

        if (prefix.Length == 0 && localName.Contains('.'))
            yield return (currentAsm, XamlRenameMap.NormalizeRuntimeFullName(localName));
    }

    private static bool TryResolveFromPrefixAndLocal(
        string prefix,
        string localName,
        string currentAsm,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap,
        out string asmName,
        out string fullName,
        Func<string, string, bool>? isKnownCandidate = null)
    {
        if (prefixMap.TryGetValue(prefix, out var targets) && targets.Count > 0)
        {
            if (isKnownCandidate is not null)
            {
                foreach (var (candidateAsm, candidateFullName) in EnumeratePrefixCandidates(prefix, localName, currentAsm, prefixMap))
                {
                    if (isKnownCandidate(candidateAsm, candidateFullName))
                    {
                        asmName = candidateAsm;
                        fullName = candidateFullName;
                        return true;
                    }
                }

                asmName = string.Empty;
                fullName = string.Empty;
                return false;
            }

            var (clrNs, targetAsm) = targets[0];
            asmName = string.IsNullOrEmpty(targetAsm) ? currentAsm : targetAsm;
            fullName = string.IsNullOrEmpty(clrNs)
                ? XamlRenameMap.NormalizeRuntimeFullName(localName)
                : XamlRenameMap.NormalizeRuntimeFullName($"{clrNs}.{localName}");
            return true;
        }

        if (prefix.Length == 0 && localName.Contains('.'))
        {
            asmName = currentAsm;
            fullName = XamlRenameMap.NormalizeRuntimeFullName(localName);
            return isKnownCandidate is null || isKnownCandidate(asmName, fullName);
        }

        asmName = string.Empty;
        fullName = string.Empty;
        return false;
    }

    private static string ExtractLocalTypeName(string runtimeFullName)
    {
        var normalized = XamlRenameMap.NormalizeRuntimeFullName(runtimeFullName);
        var plus = normalized.IndexOf('+');
        var searchSlice = plus >= 0 ? normalized[..plus] : normalized;
        var lastDot = searchSlice.LastIndexOf('.');
        return lastDot >= 0 ? normalized[(lastDot + 1)..] : normalized;
    }

    private static string ResolveAssemblyName(Dictionary<short, string> assemblies, short assemblyId, string fallback) =>
        assemblies.TryGetValue(assemblyId, out var asm) && !string.IsNullOrEmpty(asm) ? asm : fallback;

    private static void AddTarget<TKey, TValue>(Dictionary<TKey, List<TValue>> dict, TKey key, TValue value)
        where TKey : notnull
    {
        if (!dict.TryGetValue(key, out var list))
        {
            list = [];
            dict[key] = list;
        }

        list.Add(value);
    }

    internal readonly record struct BindingPathSegment(
        string Raw,
        string PropertyName,
        bool IsAttached,
        string? AttachedOwnerToken,
        string IndexerSuffix)
    {
        public bool HasIndexer => IndexerSuffix.Length > 0;
    }

    private static bool HandleRewriteBindingPropertyRecord(
        string attrName,
        string value,
        BamlRecord record,
        Stack<BamlElementScope> scopeStack,
        Stack<BamlBindingFrame> bindingFrames,
        string currentAsm,
        XamlRenameMap map,
        Dictionary<string, List<(string ClrNs, string AsmName)>> prefixMap)
    {
        var curScope = scopeStack.Count > 0 ? scopeStack.Peek() : default;
        if (curScope.IsBinding && bindingFrames.Count > 0)
        {
            var frame = bindingFrames.Peek();
            if (string.Equals(attrName, "ElementName", StringComparison.Ordinal))
            {
                frame.ElementName = value;
                return true;
            }
            if (string.Equals(attrName, "Path", StringComparison.Ordinal))
            {
                frame.PendingPaths.Add(record);
                return true;
            }
            if (string.Equals(attrName, "Source", StringComparison.Ordinal))
            {
                frame.HasExplicitSource = true;
                return false;
            }
            if (string.Equals(attrName, "RelativeSource", StringComparison.Ordinal))
            {
                frame.HasRelativeSource = true;
                if (TryParseRelativeSource(value, currentAsm, prefixMap, out var isSelf, out var anc, map.ContainsKnownType))
                {
                    frame.RelativeSelf = isSelf;
                    frame.AncestorType = anc;
                }
                return false;
            }
        }
        else if (curScope.IsRelativeSource && bindingFrames.Count > 0)
        {
            var frame = bindingFrames.Peek();
            if (string.Equals(attrName, "Mode", StringComparison.Ordinal))
            {
                frame.RelativeSelf = IsRelativeSourceSelfToken(value);
                return true;
            }
            if (string.Equals(attrName, "AncestorType", StringComparison.Ordinal))
            {
                if (TryExtractTypeArg(value, currentAsm, prefixMap, out var ancAsm, out var ancFull, map.ContainsKnownType))
                    frame.AncestorType = (ancAsm, ancFull);
                return false;
            }
        }

        return false;
    }

    private static (string Asm, string FullName)? FindHostElementType(Stack<BamlElementScope> scopeStack)
    {
        foreach (var scope in scopeStack)
        {
            if (IsBindingWrapperElement(scope.TypeId, scope.ElementFullName))
                continue;

            return string.IsNullOrEmpty(scope.ElementFullName)
                ? null
                : (scope.ElementAsm, scope.ElementFullName);
        }

        return null;
    }

    private static (string Asm, string FullName)? ResolveBamlBindingTarget(
        BamlBindingFrame frame,
        (string Asm, string FullName)? hostElementType,
        Dictionary<string, (string Asm, string FullName)> namedElements)
    {
        if (frame.HasExplicitSource)
            return null;

        if (frame.HasRelativeSource)
        {
            if (frame.RelativeSelf)
                return hostElementType;

            return frame.AncestorType;
        }

        if (!string.IsNullOrWhiteSpace(frame.ElementName))
            return namedElements.TryGetValue(frame.ElementName, out var named) ? named : null;

        return frame.InheritedDataContext;
    }

    private readonly record struct BamlElementScope(
        short TypeId,
        string ElementAsm,
        string ElementFullName,
        (string Asm, string FullName)? DataContext,
        bool IsBinding,
        bool IsRelativeSource);

    private sealed class BamlBindingFrame((string Asm, string FullName)? inheritedDataContext)
    {
        public (string Asm, string FullName)? InheritedDataContext { get; } = inheritedDataContext;
        public string? ElementName { get; set; }
        public bool HasExplicitSource { get; set; }
        public bool HasRelativeSource { get; set; }
        public bool RelativeSelf { get; set; }
        public (string Asm, string FullName)? AncestorType { get; set; }
        public List<BamlRecord> PendingPaths { get; } = [];
    }
}
