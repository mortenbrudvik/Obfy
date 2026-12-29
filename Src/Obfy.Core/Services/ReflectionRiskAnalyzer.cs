using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Obfy.Core.Models;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

/// <summary>
/// Static IL analyzer that surfaces framework auto-exclusions and remaining reflection,
/// dynamic dispatch, serialization, and <c>INotifyPropertyChanged</c> risks for a given
/// <see cref="ObfySettings"/> configuration.
/// </summary>
public sealed class ReflectionRiskAnalyzer : IReflectionRiskAnalyzer
{
    private static readonly HashSet<string> ReflectionMemberMethods = new(StringComparer.Ordinal)
    {
        "GetMethod",
        "GetProperty",
        "GetField",
        "GetEvent",
        "GetMember",
        "InvokeMember",
        "GetDeclaredMethod",
        "GetDeclaredProperty",
        "GetDeclaredField",
        "GetDeclaredEvent"
    };

    private static readonly HashSet<string> DynamicBinderMethods = new(StringComparer.Ordinal)
    {
        "GetMember",
        "SetMember",
        "InvokeMember"
    };

    private static readonly HashSet<string> EnumStringMethods = new(StringComparer.Ordinal)
    {
        "Parse",
        "TryParse",
        "GetName",
        "GetNames",
        "IsDefined"
    };

    /// <inheritdoc/>
    public async Task<AssemblyAnalysisResult> AnalyzeFileAsync(
        string assemblyPath,
        ObfySettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        ArgumentNullException.ThrowIfNull(settings);

        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException($"Assembly not found: {assemblyPath}", assemblyPath);

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var bytes = File.ReadAllBytes(assemblyPath);
            if (WebcilContainer.TryUnwrap(bytes, out var peBytes, out _))
                bytes = peBytes;

            using var module = ModuleDefMD.Load(bytes);
            return AnalyzeModule(module, settings, assemblyPath);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public AssemblyAnalysisResult AnalyzeModule(ModuleDef module, ObfySettings settings, string? assemblyPath = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(settings);

        var prepared = settings.Clone();
        prepared.ApplyLevel();

        var frameworkPlan = prepared.SymbolRenaming.AutoDetectFrameworks
            ? FrameworkAutoExclusionAnalyzer.Analyze([module])
            : FrameworkPreservationPlan.Empty;

        var types = module.GetTypes()
            .Where(static t => !t.IsGlobalModuleType && !ObfuscatorHelpers.IsRuntimeHelper(t))
            .ToList();

        var typesByFullName = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
        var typesByShortName = new Dictionary<string, List<TypeDef>>(StringComparer.Ordinal);
        var totalMethods = 0;

        foreach (var type in types)
        {
            totalMethods += type.Methods.Count;
            typesByFullName.TryAdd(type.FullName, type);
            if (type.FullName.Contains('/'))
            {
                typesByFullName.TryAdd(type.FullName.Replace('/', '.'), type);
                typesByFullName.TryAdd(type.FullName.Replace('/', '+'), type);
            }

            if (!typesByShortName.TryGetValue(type.Name.String, out var bucket))
            {
                bucket = new List<TypeDef>();
                typesByShortName[type.Name.String] = bucket;
            }

            bucket.Add(type);
        }

        var risks = new List<ReflectionRiskFinding>();
        if (prepared.SymbolRenaming.Enabled)
        {
            var xamlTypes = prepared.SymbolRenaming.PreserveXaml || prepared.SymbolRenaming.RewriteXaml
                ? XamlAssemblyInspector.CollectReferencedTypes(module)
                : null;

            var ctx = new RiskScanContext(
                prepared,
                frameworkPlan,
                xamlTypes,
                typesByFullName,
                typesByShortName);

            foreach (var type in types)
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    ScanMethod(type, method, ctx, risks);
                }
            }
        }

        var deduplicated = risks
            .GroupBy(static r => (r.Category, r.Location, r.TargetSymbol ?? string.Empty, r.Pattern))
            .Select(static g => g.OrderByDescending(static r => r.Severity).First())
            .OrderByDescending(static r => r.Severity)
            .ThenBy(static r => r.Location, StringComparer.Ordinal)
            .ThenBy(static r => r.Category, StringComparer.Ordinal)
            .ToList();

        return new AssemblyAnalysisResult(
            assemblyPath ?? module.Location ?? module.Name.String,
            frameworkPlan.Summaries,
            deduplicated,
            types.Count,
            totalMethods);
    }

    private static void ScanMethod(
        TypeDef declaringType,
        MethodDef method,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        var instrs = method.Body.Instructions;
        var location = $"{declaringType.FullName}.{method.Name}";

        for (var i = 0; i < instrs.Count; i++)
        {
            var instr = instrs[i];
            if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt && instr.OpCode != OpCodes.Newobj)
                continue;

            if (instr.Operand is not IMethod target)
                continue;

            var targetDeclaring = target.DeclaringType?.FullName ?? string.Empty;
            var targetName = target.Name.String;

            // 1. Dynamic type lookup: Type.GetType, Assembly.GetType, Module.GetType, Activator.CreateInstance(string, string)
            if (IsDynamicTypeLookup(targetDeclaring, targetName, target))
            {
                AnalyzeDynamicTypeLookup(instrs, i, location, $"{ShortType(targetDeclaring)}.{targetName}", ctx, risks);
                continue;
            }

            // 2. Reflection member lookup: Type.GetMethod/GetProperty/GetField/GetEvent/InvokeMember, Delegate.CreateDelegate
            if (IsReflectionMemberLookup(targetDeclaring, targetName, target))
            {
                AnalyzeReflectionMemberLookup(instrs, i, location, $"{ShortType(targetDeclaring)}.{targetName}", ctx, risks);
                continue;
            }

            // 3. C# dynamic call-site binder: Microsoft.CSharp.RuntimeBinder.Binder.GetMember/SetMember/InvokeMember
            if (targetDeclaring == "Microsoft.CSharp.RuntimeBinder.Binder" && DynamicBinderMethods.Contains(targetName))
            {
                AnalyzeDynamicDispatch(instrs, i, location, targetName, ctx, risks);
                continue;
            }

            // 4. Serialization by member name: JsonSerializer, JsonConvert, XmlSerializer, DataContractSerializer
            if (IsSerializerCall(targetDeclaring, targetName, instr.OpCode))
            {
                AnalyzeSerializerCall(instrs, i, target, location, ctx, risks);
                continue;
            }

            // 5. Type.Name / Type.FullName on in-module type & Enum string APIs
            if (targetDeclaring is "System.Reflection.MemberInfo" or "System.Type" &&
                targetName is "get_Name" or "get_FullName")
            {
                AnalyzeTypeNameAccess(instrs, i, location, targetName, ctx, risks);
                continue;
            }

            if (targetDeclaring == "System.Enum" && EnumStringMethods.Contains(targetName))
            {
                AnalyzeEnumStringCall(instrs, i, target, location, targetName, ctx, risks);
                continue;
            }

            // 6. PropertyChangedEventArgs("Prop") / PropertyChangingEventArgs("Prop")
            if (instr.OpCode == OpCodes.Newobj &&
                targetName == ".ctor" &&
                targetDeclaring is "System.ComponentModel.PropertyChangedEventArgs" or "System.ComponentModel.PropertyChangingEventArgs")
            {
                AnalyzePropertyChangedLiteral(declaringType, instrs, i, location, ctx, risks);
            }
        }
    }

    private static bool IsDynamicTypeLookup(string declaring, string name, IMethod method)
    {
        if (name == "GetType" && declaring is "System.Type" or "System.Reflection.Assembly" or "System.Reflection.Module")
            return HasStringParam(method);

        if (declaring == "System.Activator" && name is "CreateInstance" or "CreateInstanceFrom")
            return HasStringParam(method);

        return false;
    }

    private static bool IsReflectionMemberLookup(string declaring, string name, IMethod method)
    {
        if (declaring is "System.Type" or "System.Reflection.TypeInfo" && ReflectionMemberMethods.Contains(name))
            return HasStringParam(method);

        if (declaring == "System.Delegate" && name == "CreateDelegate")
            return HasStringParam(method);

        return false;
    }

    private static bool IsSerializerCall(string declaring, string name, OpCode opCode)
    {
        if (declaring == "System.Text.Json.JsonSerializer" &&
            name is "Serialize" or "Deserialize" or "SerializeAsync" or "DeserializeAsync" or "SerializeToNode" or "SerializeToElement" or "SerializeToUtf8Bytes")
        {
            return true;
        }

        if (declaring == "Newtonsoft.Json.JsonConvert" &&
            name is "SerializeObject" or "DeserializeObject" or "PopulateObject")
        {
            return true;
        }

        if (opCode == OpCodes.Newobj && name == ".ctor" &&
            declaring is "System.Xml.Serialization.XmlSerializer" or "System.Runtime.Serialization.DataContractSerializer" or "System.Runtime.Serialization.Json.DataContractJsonSerializer")
        {
            return true;
        }

        return false;
    }

    private static void AnalyzeDynamicTypeLookup(
        IList<Instruction> instrs,
        int callIndex,
        string location,
        string pattern,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        if (!ctx.Settings.SymbolRenaming.RenameTypes)
            return;

        var literal = FindLastStringLiteral(instrs, callIndex, window: 6);
        if (literal is not null)
        {
            var typeName = ExtractTypeNameFromAssemblyQualified(literal);
            if (ctx.TryResolveInModuleType(typeName, out var resolved))
            {
                if (ctx.IsTypePreserved(resolved))
                    return;

                risks.Add(new ReflectionRiskFinding(
                    ReflectionRiskSeverity.High,
                    "DynamicTypeLookup",
                    location,
                    pattern,
                    resolved.FullName,
                    $"Looks up in-module type '{resolved.FullName}' by name via {pattern}; renaming it will return null or throw.",
                    "type",
                    resolved.FullName));
                return;
            }

            // Ignore well-known framework type lookups (System.*, Microsoft.*).
            if (typeName.StartsWith("System.", StringComparison.Ordinal) ||
                typeName.StartsWith("Microsoft.", StringComparison.Ordinal))
            {
                return;
            }

            return;
        }

        risks.Add(new ReflectionRiskFinding(
            ReflectionRiskSeverity.Medium,
            "DynamicTypeLookup",
            location,
            pattern,
            null,
            $"Dynamic {pattern} uses a runtime string; exclude any target types loaded by name.",
            null,
            null));
    }

    private static void AnalyzeReflectionMemberLookup(
        IList<Instruction> instrs,
        int callIndex,
        string location,
        string pattern,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        var literal = FindLastStringLiteral(instrs, callIndex, window: 6);
        var targetType = FindLastInModuleTypeToken(instrs, callIndex, window: 12, ctx);

        if (literal is not null)
        {
            if (targetType is not null)
            {
                if (IsNamedMemberPreservedOnType(targetType, literal, ctx))
                    return;

                if (!HasNamedMember(targetType, literal))
                    return;

                risks.Add(new ReflectionRiskFinding(
                    ReflectionRiskSeverity.High,
                    "ReflectionMemberLookup",
                    location,
                    pattern,
                    $"{targetType.FullName}.{literal}",
                    $"Looks up member '{literal}' on '{targetType.FullName}' via {pattern}; renaming it will break reflection.",
                    "type",
                    targetType.FullName));
                return;
            }

            // Unknown receiver type: check if any un-excluded in-module member carries this exact name.
            var matchedType = FindFirstUnpreservedMemberOwner(literal, ctx);
            if (matchedType is not null)
            {
                risks.Add(new ReflectionRiskFinding(
                    ReflectionRiskSeverity.High,
                    "ReflectionMemberLookup",
                    location,
                    pattern,
                    $"{matchedType.FullName}.{literal}",
                    $"Looks up member '{literal}' via {pattern} (matching '{matchedType.FullName}.{literal}').",
                    "method",
                    literal));
            }

            return;
        }

        if (targetType is not null && !ctx.IsTypePreserved(targetType))
        {
            risks.Add(new ReflectionRiskFinding(
                ReflectionRiskSeverity.Medium,
                "ReflectionMemberLookup",
                location,
                pattern,
                targetType.FullName,
                $"Dynamic {pattern} on '{targetType.FullName}' uses a runtime member name; consider excluding the type.",
                "type",
                targetType.FullName));
        }
        else if (targetType is null)
        {
            risks.Add(new ReflectionRiskFinding(
                ReflectionRiskSeverity.Medium,
                "ReflectionMemberLookup",
                location,
                pattern,
                null,
                $"Dynamic {pattern} uses a runtime member name; verify reflected members are excluded.",
                null,
                null));
        }
    }

    private static void AnalyzeDynamicDispatch(
        IList<Instruction> instrs,
        int callIndex,
        string location,
        string binderMethod,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        // C# emits: ldstr "MemberName"; ldnull (typeArgs); ldtoken <ctx>; call GetTypeFromHandle;
        // ldc.i4 N; newarr CSharpArgumentInfo; dup; ... call CSharpArgumentInfo.Create; stelem.ref; call Binder.InvokeMember.
        string? memberName = null;
        for (var i = callIndex - 1; i >= Math.Max(0, callIndex - 32); i--)
        {
            if (instrs[i].OpCode == OpCodes.Call &&
                instrs[i].Operand is IMethod m &&
                m.DeclaringType?.FullName == "Microsoft.CSharp.RuntimeBinder.Binder")
            {
                break;
            }

            if (instrs[i].OpCode == OpCodes.Ldstr && instrs[i].Operand is string s && s.Length > 0)
            {
                // Skip named-argument strings passed directly to CSharpArgumentInfo.Create(flags, "argName").
                if (i + 1 < callIndex &&
                    instrs[i + 1].OpCode == OpCodes.Call &&
                    instrs[i + 1].Operand is IMethod nextCall &&
                    nextCall.DeclaringType?.FullName == "Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfo")
                {
                    continue;
                }

                memberName = s;
                break;
            }
        }

        if (string.IsNullOrEmpty(memberName))
            return;

        var owner = FindFirstUnpreservedMemberOwner(memberName, ctx);
        if (owner is null)
            return;

        risks.Add(new ReflectionRiskFinding(
            ReflectionRiskSeverity.High,
            "DynamicDispatch",
            location,
            $"dynamic.{memberName} (Binder.{binderMethod})",
            $"{owner.FullName}.{memberName}",
            $"C# 'dynamic' binds member '{memberName}' by name at runtime (matches '{owner.FullName}.{memberName}').",
            "type",
            owner.FullName));
    }

    private static void AnalyzeSerializerCall(
        IList<Instruction> instrs,
        int callIndex,
        IMethod target,
        string location,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        if (!ctx.Settings.SymbolRenaming.RenameProperties && !ctx.Settings.SymbolRenaming.RenameFields)
            return;

        var candidateTypes = new HashSet<TypeDef>();

        if (target is MethodSpec { GenericInstMethodSig: { } genSig })
        {
            foreach (var arg in genSig.GenericArguments)
            {
                foreach (var extracted in FrameworkAutoExclusionAnalyzer.ExtractInSetTypes(arg, ctx.TypesByFullName))
                    candidateTypes.Add(extracted);
            }
        }
        else
        {
            var tokenType = FindLastInModuleTypeToken(instrs, callIndex, window: 8, ctx);
            if (tokenType is not null)
                candidateTypes.Add(tokenType);
        }

        foreach (var dto in candidateTypes)
        {
            if (dto.IsEnum || !HasUnpreservedPublicDataMember(dto, ctx))
                continue;

            var serializerName = $"{ShortType(target.DeclaringType?.FullName ?? "")}.{target.Name}";
            risks.Add(new ReflectionRiskFinding(
                ReflectionRiskSeverity.Medium,
                "SerializationByName",
                location,
                serializerName,
                dto.FullName,
                $"Serializes '{dto.FullName}' via {serializerName}, but its public data members are not excluded from renaming.",
                "type",
                dto.FullName));
        }
    }

    private static void AnalyzeTypeNameAccess(
        IList<Instruction> instrs,
        int callIndex,
        string location,
        string getterName,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        if (!ctx.Settings.SymbolRenaming.RenameTypes)
            return;

        // Only flag direct typeof(T).Name / typeof(T).FullName patterns: ldtoken T; call Type.GetTypeFromHandle; callvirt get_Name/get_FullName
        if (callIndex < 2)
            return;

        var prev = instrs[callIndex - 1];
        var prev2 = instrs[callIndex - 2];
        if (prev.OpCode != OpCodes.Call ||
            prev.Operand is not IMethod { Name.String: "GetTypeFromHandle", DeclaringType.FullName: "System.Type" })
        {
            return;
        }

        if (prev2.OpCode != OpCodes.Ldtoken || prev2.Operand is not ITypeDefOrRef typeRef)
            return;

        if (!ctx.TryResolveInModuleType(typeRef.FullName, out var resolved) || ctx.IsTypePreserved(resolved))
            return;

        var propLabel = getterName == "get_FullName" ? "FullName" : "Name";
        risks.Add(new ReflectionRiskFinding(
            ReflectionRiskSeverity.Info,
            "TypeNameAccess",
            location,
            $"typeof({resolved.Name}).{propLabel}",
            resolved.FullName,
            $"Reads runtime type {propLabel} of '{resolved.FullName}'; if used as a key or protocol identifier, exclude this type.",
            "type",
            resolved.FullName));
    }

    private static void AnalyzeEnumStringCall(
        IList<Instruction> instrs,
        int callIndex,
        IMethod target,
        string location,
        string methodName,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        TypeDef? enumType = null;
        if (target is MethodSpec { GenericInstMethodSig.GenericArguments.Count: > 0 } gen)
        {
            enumType = FrameworkAutoExclusionAnalyzer.ExtractInSetTypes(gen.GenericInstMethodSig.GenericArguments[0], ctx.TypesByFullName)
                .FirstOrDefault(static t => t.IsEnum);
        }
        else
        {
            var tokenType = FindLastInModuleTypeToken(instrs, callIndex, window: 8, ctx);
            if (tokenType?.IsEnum == true)
                enumType = tokenType;
        }

        if (enumType is null || ctx.IsTypePreserved(enumType))
            return;

        // Literal enum fields are not renamed by Obfy, so Enum.Parse still works, but flag as Info
        // if the enum type itself is renamed (e.g. for diagnostics/serialization of enum type names).
        risks.Add(new ReflectionRiskFinding(
            ReflectionRiskSeverity.Info,
            "EnumStringParsing",
            location,
            $"Enum.{methodName}<{enumType.Name}>",
            enumType.FullName,
            $"Calls Enum.{methodName} on '{enumType.FullName}'. Enum member names are preserved by Obfy, but the enum type name will be renamed unless excluded.",
            "type",
            enumType.FullName));
    }

    private static void AnalyzePropertyChangedLiteral(
        TypeDef declaringType,
        IList<Instruction> instrs,
        int callIndex,
        string location,
        RiskScanContext ctx,
        List<ReflectionRiskFinding> risks)
    {
        if (!ctx.Settings.SymbolRenaming.RenameProperties || ctx.Settings.SymbolRenaming.RewriteXaml)
            return;

        var propName = FindLastStringLiteral(instrs, callIndex, window: 3);
        if (string.IsNullOrEmpty(propName))
            return;

        var prop = declaringType.Properties.FirstOrDefault(p => string.Equals(p.Name.String, propName, StringComparison.Ordinal));
        if (prop is null || ctx.IsPropertyPreserved(prop))
            return;

        risks.Add(new ReflectionRiskFinding(
            ReflectionRiskSeverity.Medium,
            "PropertyChangedLiteral",
            location,
            $"new PropertyChangedEventArgs(\"{propName}\")",
            $"{declaringType.FullName}.{propName}",
            $"Raises PropertyChanged for literal \"{propName}\" on '{declaringType.FullName}', which will be renamed unless excluded or XAML preservation/rewriting is enabled.",
            "type",
            declaringType.FullName));
    }

    private static string? FindLastStringLiteral(IList<Instruction> instrs, int index, int window)
    {
        for (var i = index - 1; i >= Math.Max(0, index - window); i--)
        {
            if (instrs[i].OpCode == OpCodes.Ldstr && instrs[i].Operand is string s)
                return s;
        }

        return null;
    }

    private static TypeDef? FindLastInModuleTypeToken(IList<Instruction> instrs, int index, int window, RiskScanContext ctx)
    {
        for (var i = index - 1; i >= Math.Max(0, index - window); i--)
        {
            if (instrs[i].OpCode == OpCodes.Ldtoken && instrs[i].Operand is ITypeDefOrRef typeRef)
            {
                if (ctx.TryResolveInModuleType(typeRef.FullName, out var found))
                    return found;
            }
        }

        return null;
    }

    private static string ExtractTypeNameFromAssemblyQualified(string literal)
    {
        var comma = literal.IndexOf(',');
        return (comma >= 0 ? literal[..comma] : literal).Trim();
    }

    private static bool HasStringParam(IMethod method)
    {
        if (method.MethodSig is null)
            return false;

        foreach (var param in method.MethodSig.Params)
        {
            if (param.RemovePinnedAndModifiers()?.ElementType == ElementType.String)
                return true;
        }

        return false;
    }

    private static string ShortType(string fullName)
    {
        var dot = fullName.LastIndexOf('.');
        return dot >= 0 && dot < fullName.Length - 1 ? fullName[(dot + 1)..] : fullName;
    }

    private static bool HasNamedMember(TypeDef type, string name) =>
        type.Methods.Any(m => string.Equals(m.Name.String, name, StringComparison.Ordinal)) ||
        type.Properties.Any(p => string.Equals(p.Name.String, name, StringComparison.Ordinal)) ||
        type.Fields.Any(f => string.Equals(f.Name.String, name, StringComparison.Ordinal)) ||
        type.Events.Any(e => string.Equals(e.Name.String, name, StringComparison.Ordinal));

    private static bool IsNamedMemberPreservedOnType(TypeDef type, string name, RiskScanContext ctx)
    {
        var found = false;
        foreach (var m in type.Methods)
        {
            if (string.Equals(m.Name.String, name, StringComparison.Ordinal))
            {
                found = true;
                if (!ctx.IsMethodPreserved(m))
                    return false;
            }
        }

        foreach (var p in type.Properties)
        {
            if (string.Equals(p.Name.String, name, StringComparison.Ordinal))
            {
                found = true;
                if (!ctx.IsPropertyPreserved(p))
                    return false;
            }
        }

        foreach (var f in type.Fields)
        {
            if (string.Equals(f.Name.String, name, StringComparison.Ordinal))
            {
                found = true;
                if (!ctx.IsFieldPreserved(f))
                    return false;
            }
        }

        return found;
    }

    private static TypeDef? FindFirstUnpreservedMemberOwner(string memberName, RiskScanContext ctx)
    {
        foreach (var type in ctx.TypesByFullName.Values)
        {
            if (HasNamedMember(type, memberName) && !IsNamedMemberPreservedOnType(type, memberName, ctx))
                return type;
        }

        return null;
    }

    private static bool HasUnpreservedPublicDataMember(TypeDef type, RiskScanContext ctx)
    {
        if (ctx.Settings.SymbolRenaming.RenameProperties)
        {
            foreach (var prop in type.Properties)
            {
                var isPublic = (prop.GetMethod?.IsPublic ?? false) || (prop.SetMethod?.IsPublic ?? false);
                if (isPublic && !ctx.IsPropertyPreserved(prop))
                    return true;
            }
        }

        if (ctx.Settings.SymbolRenaming.RenameFields)
        {
            foreach (var field in type.Fields)
            {
                if (field.IsPublic && !field.IsLiteral && !field.IsSpecialName && !ctx.IsFieldPreserved(field))
                    return true;
            }
        }

        return false;
    }

    private sealed class RiskScanContext
    {
        private readonly ObfySettings _riskScanSettings;
        private readonly FrameworkPreservationPlan _riskScanFrameworkPlan;
        private readonly IReadOnlySet<string>? _riskScanXamlTypes;
        private readonly Dictionary<string, TypeDef> _riskScanTypesByFullName;
        private readonly Dictionary<string, List<TypeDef>> _riskScanTypesByShortName;

        public RiskScanContext(
            ObfySettings settings,
            FrameworkPreservationPlan frameworkPlan,
            IReadOnlySet<string>? xamlTypes,
            Dictionary<string, TypeDef> typesByFullName,
            Dictionary<string, List<TypeDef>> typesByShortName)
        {
            _riskScanSettings = settings;
            _riskScanFrameworkPlan = frameworkPlan;
            _riskScanXamlTypes = xamlTypes;
            _riskScanTypesByFullName = typesByFullName;
            _riskScanTypesByShortName = typesByShortName;
        }

        public ObfySettings Settings => _riskScanSettings;

        public Dictionary<string, TypeDef> TypesByFullName => _riskScanTypesByFullName;

        public bool TryResolveInModuleType(string typeName, out TypeDef resolved)
        {
            if (_riskScanTypesByFullName.TryGetValue(typeName, out resolved!))
                return true;

            if (_riskScanTypesByShortName.TryGetValue(typeName, out var list) && list.Count == 1)
            {
                resolved = list[0];
                return true;
            }

            resolved = null!;
            return false;
        }

        public bool IsTypePreserved(TypeDef type)
        {
            if (_riskScanFrameworkPlan.ShouldPreserveType(type))
                return true;

            if (_riskScanSettings.SymbolRenaming.PreservePublicApi && ObfuscatorHelpers.IsExternallyVisible(type))
                return true;

            if (_riskScanXamlTypes is not null && _riskScanXamlTypes.Contains(type.FullName.Replace('/', '.')))
                return true;

            if (ObfuscatorHelpers.IsExcluded(type, _riskScanSettings.Exclusions))
                return true;

            if (ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Renaming))
                return true;

            if (MemberRuleEvaluator.MatchesAnyRule(type, _riskScanSettings.Exclusions.Rules, ObfuscationFeature.Renaming))
                return true;

            if (PlatformExclusions.ShouldPreserveTypeNameForProfile(type, _riskScanSettings.RuntimeProfile))
                return true;

            return false;
        }

        public bool IsMethodPreserved(MethodDef method)
        {
            if (method.DeclaringType is { } t && IsTypeExcludedWithMembers(t))
                return true;

            if (_riskScanFrameworkPlan.ShouldPreserveMethod(method))
                return true;

            if (_riskScanSettings.SymbolRenaming.PreservePublicApi && ObfuscatorHelpers.IsExternallyVisible(method))
                return true;

            if (ObfuscatorHelpers.MethodMatchesExclusion(method, _riskScanSettings.Exclusions))
                return true;

            if (ObfuscatorHelpers.HasExcludedAttribute(method, _riskScanSettings.Exclusions) ||
                ObfuscationAttributeRules.IsExcluded(method, ObfuscationFeature.Renaming) ||
                MemberRuleEvaluator.MatchesAnyRule(method, _riskScanSettings.Exclusions.Rules, ObfuscationFeature.Renaming) ||
                PlatformExclusions.ShouldPreserveMemberNameForProfile(method, _riskScanSettings.RuntimeProfile))
            {
                return true;
            }

            return method.IsVirtual || method.HasOverrides || method.IsConstructor || method.IsStaticConstructor;
        }

        public bool IsPropertyPreserved(PropertyDef prop)
        {
            if (prop.DeclaringType is { } t && IsTypeExcludedWithMembers(t))
                return true;

            if (_riskScanFrameworkPlan.ShouldPreserveProperty(prop))
                return true;

            var isPublic = (prop.GetMethod?.IsPublic ?? false) || (prop.SetMethod?.IsPublic ?? false);
            var isExternallyVisible = ObfuscatorHelpers.IsExternallyVisible(prop.GetMethod) ||
                                      ObfuscatorHelpers.IsExternallyVisible(prop.SetMethod);
            if (_riskScanSettings.SymbolRenaming.PreservePublicApi && isExternallyVisible)
                return true;

            if (_riskScanSettings.SymbolRenaming.PreserveXaml && isPublic &&
                prop.DeclaringType is not null &&
                ObfuscatorHelpers.LooksLikeXamlBindable(prop.DeclaringType))
            {
                return true;
            }

            if (ObfuscatorHelpers.HasExcludedAttribute(prop, _riskScanSettings.Exclusions) ||
                ObfuscationAttributeRules.IsExcluded(prop, ObfuscationFeature.Renaming) ||
                MemberRuleEvaluator.MatchesAnyRule(prop, _riskScanSettings.Exclusions.Rules, ObfuscationFeature.Renaming) ||
                PlatformExclusions.ShouldPreserveMemberNameForProfile(prop, _riskScanSettings.RuntimeProfile))
            {
                return true;
            }

            return false;
        }

        public bool IsFieldPreserved(FieldDef field)
        {
            if (field.DeclaringType is { } t && IsTypeExcludedWithMembers(t))
                return true;

            if (_riskScanFrameworkPlan.ShouldPreserveField(field))
                return true;

            if (_riskScanSettings.SymbolRenaming.PreservePublicApi && ObfuscatorHelpers.IsExternallyVisible(field))
                return true;

            if (field.IsLiteral)
                return true;

            if (ObfuscatorHelpers.HasExcludedAttribute(field, _riskScanSettings.Exclusions) ||
                ObfuscationAttributeRules.IsExcluded(field, ObfuscationFeature.Renaming) ||
                MemberRuleEvaluator.MatchesAnyRule(field, _riskScanSettings.Exclusions.Rules, ObfuscationFeature.Renaming) ||
                PlatformExclusions.ShouldPreserveMemberNameForProfile(field, _riskScanSettings.RuntimeProfile))
            {
                return true;
            }

            return false;
        }

        private bool IsTypeExcludedWithMembers(TypeDef type)
        {
            for (var current = type; current is not null; current = current.DeclaringType)
            {
                if (ObfuscatorHelpers.IsExcluded(current, _riskScanSettings.Exclusions))
                    return true;
                if (PlatformExclusions.ShouldPreserveTypeNameForProfile(current, _riskScanSettings.RuntimeProfile))
                    return true;
            }

            if (ObfuscationAttributeRules.IsExcluded(type, ObfuscationFeature.Renaming) &&
                ObfuscationAttributeRules.ApplyToMembers(type, ObfuscationFeature.Renaming))
            {
                return true;
            }

            return MemberRuleEvaluator.MatchesAnyRule(type, _riskScanSettings.Exclusions.Rules, ObfuscationFeature.Renaming);
        }
    }
}
