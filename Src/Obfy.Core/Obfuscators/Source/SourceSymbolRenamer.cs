using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Source;

/// <summary>
/// Renames symbols in C# source code using Roslyn's semantic model.
/// </summary>
/// <remarks>
/// Renaming is driven by resolved symbols, not identifier text: only symbols declared in the source
/// are renamed, and each identifier is rewritten based on the symbol it binds to. This keeps distinct
/// symbols that happen to share a name (locals in different methods, a field and an unrelated method
/// parameter, or a framework member with the same name) independent, and never touches identifiers
/// that resolve to types or members outside the source being obfuscated.
/// </remarks>
public class SourceSymbolRenamer : IObfuscator
{
    private readonly INameGenerator _nameGenerator;
    private readonly ILogger<SourceSymbolRenamer> _logger;

    public SourceSymbolRenamer(INameGenerator nameGenerator, ILogger<SourceSymbolRenamer> logger)
    {
        _nameGenerator = nameGenerator;
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "SourceSymbolRenaming";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.SymbolRenaming;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.SourceCode;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.SymbolRenaming.Enabled;

    /// <inheritdoc/>
    public async Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var compilation = context.RequireCompilation();
        var settings = context.Settings.SymbolRenaming;
        var scope = new SourceScope(context.Settings, context.Warnings);
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting source symbol renaming with mode {Mode}", settings.Mode);

        try
        {
            _nameGenerator.Reset();
            scope.WarnIfInclusionsMatchedNothing(compilation, context.Warnings);

            // Pass 1: choose a new name for every renamable source-declared symbol, keyed by symbol
            // identity so the decision is independent of how the name is spelled at each use site.
            var renames = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);

            // A generated name must not equal an identifier the code already uses: a kept parameter "a"
            // would capture a renamed method "a" at its call sites (CS0149), and so on.
            var reservedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tree in compilation.SyntaxTrees)
            {
                var treeRoot = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                foreach (var token in treeRoot.DescendantTokens())
                {
                    if (token.IsKind(SyntaxKind.IdentifierToken))
                        reservedNames.Add(token.ValueText);
                }
            }

            _nameGenerator.ReserveRange(reservedNames);

            CollectMetadataAndNamespacePreservation(
                compilation,
                settings,
                scope,
                out var contractKeptInterfaceImpls,
                out var preservedNamespaces,
                out var namespacesWithIncludedTypes);

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var model = compilation.GetSemanticModel(tree);
                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);

                foreach (var node in root.DescendantNodes())
                {
                    if (node is BaseNamespaceDeclarationSyntax nsDecl)
                    {
                        if (settings.RenameNamespaces)
                        {
                            foreach (var (_, nsSymbol) in GetNamespaceDeclarationParts(nsDecl, model, compilation))
                            {
                                if (renames.ContainsKey(nsSymbol))
                                    continue;

                                if (!ShouldRenameNamespace(
                                        nsSymbol,
                                        compilation,
                                        context.Settings,
                                        preservedNamespaces,
                                        namespacesWithIncludedTypes))
                                {
                                    continue;
                                }

                                renames[nsSymbol] = GenerateUniqueSourceName(nsSymbol.Name, settings.Mode, reservedNames);
                            }
                        }

                        continue;
                    }

                    if (!TryGetDeclarationIdentifier(node, model, out _, out var symbol) || symbol == null)
                        continue;

                    var definition = Canonical(symbol, compilation);
                    if (renames.ContainsKey(definition))
                        continue;

                    if (!ShouldRenameDeclaration(node, definition, settings, scope, contractKeptInterfaceImpls))
                        continue;
                    if (IsExcludedOnPartialImplementation(definition, scope.Warnings))
                        continue;

                    // A record positional parameter also declares a synthesized property of the same
                    // name. Check the backing property against all renaming rules before accepting the pair,
                    // or a positional property implementing an interface / excluded / XAML-bindable gets broken.
                    IPropertySymbol? recordProperty = null;
                    if (node is ParameterSyntax paramNode)
                    {
                        recordProperty = FindPositionalRecordProperty(paramNode, definition);
                        if (recordProperty != null && !ShouldRenameRecordProperty(recordProperty, settings, scope, contractKeptInterfaceImpls))
                            continue;
                    }

                    var newName = GenerateUniqueSourceName(definition.Name, settings.Mode, reservedNames);
                    renames[definition] = newName;

                    if (recordProperty != null)
                        renames[recordProperty.OriginalDefinition] = newName;
                }
            }

            if (renames.Count == 0)
            {
                _logger.LogInformation("No symbols eligible for renaming");
                return ObfuscationResult.Successful(stats);
            }

            // Pass 2: per tree, map each identifier token that binds to a renamed symbol to its new
            // name, then rewrite exactly those tokens.
            var newTrees = new List<SyntaxTree>();
            var countedNamespaces = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var model = compilation.GetSemanticModel(tree);
                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);

                var tokenRenames = new Dictionary<SyntaxToken, string>();

                foreach (var node in root.DescendantNodes())
                {
                    if (node is BaseNamespaceDeclarationSyntax nsDecl)
                    {
                        foreach (var (nsToken, nsSymbol) in GetNamespaceDeclarationParts(nsDecl, model, compilation))
                        {
                            if (renames.TryGetValue(nsSymbol, out var nsNewName))
                            {
                                tokenRenames[nsToken] = nsNewName;
                                if (countedNamespaces.Add(nsSymbol))
                                    CountDeclaration(nsSymbol, stats);
                            }
                        }

                        continue;
                    }

                    // Declaration identifiers
                    if (TryGetDeclarationIdentifier(node, model, out var token, out var declared) &&
                        declared != null &&
                        renames.TryGetValue(Canonical(declared, compilation), out var declName))
                    {
                        tokenRenames[token] = declName;
                        // A partial method/property is declared twice (definition and implementation) but is one member.
                        if (!IsPartialImplementationPart(declared))
                            CountDeclaration(declared, stats);
                        continue;
                    }

                    // Constructor / destructor names spell the containing type, so they must follow
                    // the type's rename even though their own symbol is not the type.
                    switch (node)
                    {
                        case ConstructorDeclarationSyntax ctor:
                            MapContainingTypeName(ctor.Identifier, model.GetDeclaredSymbol(ctor), renames, tokenRenames);
                            break;
                        case DestructorDeclarationSyntax dtor:
                            MapContainingTypeName(dtor.Identifier, model.GetDeclaredSymbol(dtor), renames, tokenRenames);
                            break;
                    }
                }

                // References: any simple name (identifier or generic name) that binds to a renamed symbol.
                foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (IsInsideNamespaceDeclarationName(name))
                        continue;
                    if (name is IdentifierNameSyntax { IsVar: true })
                        continue;
                    if (model.GetAliasInfo(name, cancellationToken) != null)
                        continue;

                    var info = model.GetSymbolInfo(name, cancellationToken);
                    var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                    if (symbol is IMethodSymbol { ReducedFrom: { } reduced })
                        symbol = reduced;
                    if (symbol == null)
                        continue;

                    symbol = Canonical(symbol, compilation);

                    if (renames.TryGetValue(symbol, out var refName))
                    {
                        tokenRenames[name.Identifier] = refName;
                        continue;
                    }

                    // Attribute names bind to the constructor, not the type. Constructors are not
                    // entered into `renames` (only ordinary methods are), so look up the type.
                    if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor)
                    {
                        var type = ctor.ContainingType.OriginalDefinition;
                        if (renames.TryGetValue(type, out var typeName))
                            tokenRenames[name.Identifier] = typeName;
                    }
                }

                if (tokenRenames.Count == 0)
                {
                    newTrees.Add(tree);
                    continue;
                }

                var rewriter = new TokenRenamingRewriter(tokenRenames, model);
                var newRoot = rewriter.Visit(root);
                newTrees.Add(CSharpSyntaxTree.Create(
                    (CSharpSyntaxNode)newRoot,
                    options: tree.Options as CSharpParseOptions,
                    path: tree.FilePath,
                    encoding: tree.Encoding));
            }

            // Keys are symbol identities. Locals and parameters print as just their name, so they carry
            // their owner, and a key that is still taken (two "i" in one method) gets a number.
            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (symbol, newName) in renames)
            {
                var key = $"{symbol.Kind}:{SymbolMapDisplay(symbol)}";
                var unique = key;
                for (var n = 2; !usedKeys.Add(unique); n++)
                    unique = $"{key}#{n}";
                context.SymbolMap[unique] = newName;
            }

            var newCompilation = compilation
                .RemoveAllSyntaxTrees()
                .AddSyntaxTrees(newTrees);
            context.Compilation = newCompilation;
            SourceOutputCheck.WarnOnNewErrors(
                "Source symbol renaming", compilation, newCompilation, context.Warnings, cancellationToken);

            _logger.LogInformation(
                "Renamed {Types} types, {Methods} methods, {Fields} fields, {Properties} properties, {Parameters} parameters",
                stats.TypesRenamed, stats.MethodsRenamed, stats.FieldsRenamed,
                stats.PropertiesRenamed, stats.ParametersRenamed);

            return ObfuscationResult.Successful(stats);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Source symbol renaming failed ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Source symbol renaming failed: {ex.Message}", ex);
        }
    }

    private static readonly HashSet<string> CompilerPatternMembers = new(StringComparer.Ordinal)
    {
        "GetEnumerator",
        "GetAsyncEnumerator",
        "MoveNext",
        "MoveNextAsync",
        "Current",
        "GetAwaiter",
        "IsCompleted",
        "GetResult",
        "OnCompleted",
        "UnsafeOnCompleted",
        "Deconstruct",
        "Add",
        "Dispose",
        "DisposeAsync",
        "Slice",
        "PrintMembers",
        "Select",
        "SelectMany",
        "Where",
        "OrderBy",
        "OrderByDescending",
        "ThenBy",
        "ThenByDescending",
        "GroupBy",
        "Join",
        "GroupJoin"
    };

    /// <summary>
    /// The symbol that stands for a declaration everywhere: the generic definition, the compilation-merged
    /// namespace, and the defining part of a partial method/property (its implementation, parameters, and
    /// type parameters are declared separately but share the name).
    /// </summary>
    private static ISymbol Canonical(ISymbol symbol, Compilation compilation)
    {
        if (symbol is INamespaceSymbol ns)
            return NormalizeNamespace(ns, compilation) ?? ns;

        symbol = symbol.OriginalDefinition;
        return symbol switch
        {
            IMethodSymbol { PartialDefinitionPart: { } definition } => definition.OriginalDefinition,
            IPropertySymbol { PartialDefinitionPart: { } definition } => definition.OriginalDefinition,
            IParameterSymbol { ContainingSymbol: IMethodSymbol { AssociatedSymbol: IPropertySymbol prop } } param
                when param.Ordinal >= 0 && param.Ordinal < prop.OriginalDefinition.Parameters.Length
                => Canonical(prop.OriginalDefinition.Parameters[param.Ordinal], compilation),
            IParameterSymbol { ContainingSymbol: IMethodSymbol { PartialDefinitionPart: { } methodDef } } param
                when param.Ordinal >= 0 && param.Ordinal < methodDef.OriginalDefinition.Parameters.Length
                => methodDef.OriginalDefinition.Parameters[param.Ordinal],
            IParameterSymbol { ContainingSymbol: IPropertySymbol { PartialDefinitionPart: { } propDef } } param
                when param.Ordinal >= 0 && param.Ordinal < propDef.OriginalDefinition.Parameters.Length
                => propDef.OriginalDefinition.Parameters[param.Ordinal],
            ITypeParameterSymbol { DeclaringMethod: IMethodSymbol { PartialDefinitionPart: { } methodDef } } tp
                when tp.Ordinal >= 0 && tp.Ordinal < methodDef.OriginalDefinition.TypeParameters.Length
                => methodDef.OriginalDefinition.TypeParameters[tp.Ordinal],
            _ => symbol
        };
    }

    private static bool IsPartialImplementationPart(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { PartialDefinitionPart: not null } => true,
        IPropertySymbol { PartialDefinitionPart: not null } => true,
        IParameterSymbol { ContainingSymbol: IMethodSymbol { PartialDefinitionPart: not null } } => true,
        IParameterSymbol { ContainingSymbol: IPropertySymbol { PartialDefinitionPart: not null } } => true,
        ITypeParameterSymbol { DeclaringMethod.PartialDefinitionPart: not null } => true,
        _ => false
    };

    private static bool IsExcludedOnPartialImplementation(ISymbol symbol, ICollection<string>? warnings) => symbol switch
    {
        IMethodSymbol { PartialImplementationPart: { } impl } => ObfuscationAttributeRules.IsExcluded(impl, ObfuscationFeature.Renaming, warnings),
        IPropertySymbol { PartialImplementationPart: { } impl } => ObfuscationAttributeRules.IsExcluded(impl, ObfuscationFeature.Renaming, warnings),
        IParameterSymbol { ContainingSymbol: IMethodSymbol { PartialImplementationPart: { } impl } } param
            when param.Ordinal >= 0 && param.Ordinal < impl.Parameters.Length
            => ObfuscationAttributeRules.IsExcluded(impl.Parameters[param.Ordinal], ObfuscationFeature.Renaming, warnings),
        IParameterSymbol { ContainingSymbol: IPropertySymbol { PartialImplementationPart: { } impl } } param
            when param.Ordinal >= 0 && param.Ordinal < impl.Parameters.Length
            => ObfuscationAttributeRules.IsExcluded(impl.Parameters[param.Ordinal], ObfuscationFeature.Renaming, warnings),
        ITypeParameterSymbol { DeclaringMethod: IMethodSymbol { PartialImplementationPart: { } impl } } tp
            when tp.Ordinal >= 0 && tp.Ordinal < impl.TypeParameters.Length
            => ObfuscationAttributeRules.IsExcluded(impl, ObfuscationFeature.Renaming, warnings) ||
               ObfuscationAttributeRules.IsExcluded(impl.TypeParameters[tp.Ordinal], ObfuscationFeature.Renaming, warnings),
        _ => false
    };

    private string GenerateUniqueSourceName(string originalName, NamingMode mode, HashSet<string> reservedNames)
    {
        string newName;
        do
        {
            newName = _nameGenerator.GenerateForSource(originalName, mode);
        } while (!reservedNames.Add(newName));

        return newName;
    }

    private static INamespaceSymbol? NormalizeNamespace(INamespaceSymbol? ns, Compilation compilation) =>
        ns == null ? null : compilation.GetCompilationNamespace(ns) ?? ns;

    private static bool IsInsideNamespaceDeclarationName(SimpleNameSyntax name)
    {
        SyntaxNode current = name;
        while (current.Parent is NameSyntax parentName)
            current = parentName;

        return current.Parent is BaseNamespaceDeclarationSyntax;
    }

    private static IEnumerable<(SyntaxToken Token, INamespaceSymbol Symbol)> GetNamespaceDeclarationParts(
        BaseNamespaceDeclarationSyntax node, SemanticModel model, Compilation compilation)
    {
        if (model.GetDeclaredSymbol(node) is not INamespaceSymbol declared)
            return [];

        var parts = new List<(SyntaxToken Token, INamespaceSymbol Symbol)>();
        NameSyntax? currentName = node.Name;
        var currentNs = NormalizeNamespace(declared, compilation);

        while (currentName != null && currentNs != null && !currentNs.IsGlobalNamespace)
        {
            switch (currentName)
            {
                case QualifiedNameSyntax qualified:
                    parts.Add((qualified.Right.Identifier, currentNs));
                    currentName = qualified.Left;
                    currentNs = NormalizeNamespace(currentNs.ContainingNamespace, compilation);
                    break;
                case SimpleNameSyntax simple:
                    parts.Add((simple.Identifier, currentNs));
                    currentName = null;
                    break;
                default:
                    currentName = null;
                    break;
            }
        }

        parts.Reverse();
        return parts;
    }

    private static void CollectMetadataAndNamespacePreservation(
        CSharpCompilation compilation,
        SymbolRenamingSettings settings,
        SourceScope scope,
        out HashSet<ISymbol> contractKeptInterfaceImpls,
        out HashSet<INamespaceSymbol> preservedNamespaces,
        out HashSet<INamespaceSymbol> namespacesWithIncludedTypes)
    {
        contractKeptInterfaceImpls = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        preservedNamespaces = new HashSet<INamespaceSymbol>(SymbolEqualityComparer.Default);
        namespacesWithIncludedTypes = new HashSet<INamespaceSymbol>(SymbolEqualityComparer.Default);

        VisitNamespace(
            compilation.Assembly.GlobalNamespace,
            compilation,
            settings,
            scope,
            contractKeptInterfaceImpls,
            preservedNamespaces,
            namespacesWithIncludedTypes);
    }

    private static void VisitNamespace(
        INamespaceSymbol ns,
        CSharpCompilation compilation,
        SymbolRenamingSettings settings,
        SourceScope scope,
        HashSet<ISymbol> contractKeptInterfaceImpls,
        HashSet<INamespaceSymbol> preservedNamespaces,
        HashSet<INamespaceSymbol> namespacesWithIncludedTypes)
    {
        foreach (var type in ns.GetTypeMembers())
        {
            VisitType(
                type,
                compilation,
                settings,
                scope,
                contractKeptInterfaceImpls,
                preservedNamespaces,
                namespacesWithIncludedTypes);
        }

        foreach (var childNs in ns.GetNamespaceMembers())
        {
            VisitNamespace(
                childNs,
                compilation,
                settings,
                scope,
                contractKeptInterfaceImpls,
                preservedNamespaces,
                namespacesWithIncludedTypes);
        }
    }

    private static void VisitType(
        INamedTypeSymbol type,
        CSharpCompilation compilation,
        SymbolRenamingSettings settings,
        SourceScope scope,
        HashSet<ISymbol> contractKeptInterfaceImpls,
        HashSet<INamespaceSymbol> preservedNamespaces,
        HashSet<INamespaceSymbol> namespacesWithIncludedTypes)
    {
        if (!type.AllInterfaces.IsEmpty)
        {
            foreach (var iface in type.AllInterfaces)
            {
                foreach (var member in iface.GetMembers())
                {
                    var impl = type.FindImplementationForInterfaceMember(member);
                    if (impl != null)
                        contractKeptInterfaceImpls.Add(Canonical(impl, compilation));
                }
            }
        }

        var containingNs = NormalizeNamespace(type.ContainingNamespace, compilation);
        if (containingNs != null && !containingNs.IsGlobalNamespace)
        {
            var preserveNs =
                IsInjectedObfyHelper(type) ||
                (settings.PreservePublicApi && IsExternallyVisible(type)) ||
                scope.IsExcludedByAttribute(type, ObfuscationFeature.Renaming) ||
                scope.IsExcluded(type) ||
                (scope.HasInclusions && !scope.IsIncluded(type, methodNameCounts: false));

            if (preserveNs)
                AddNamespaceAndAncestors(containingNs, preservedNamespaces, compilation);
            else if (scope.HasInclusions)
                AddNamespaceAndAncestors(containingNs, namespacesWithIncludedTypes, compilation);
        }

        foreach (var nested in type.GetTypeMembers())
        {
            VisitType(
                nested,
                compilation,
                settings,
                scope,
                contractKeptInterfaceImpls,
                preservedNamespaces,
                namespacesWithIncludedTypes);
        }
    }

    private static void AddNamespaceAndAncestors(
        INamespaceSymbol ns,
        HashSet<INamespaceSymbol> target,
        Compilation compilation)
    {
        for (var current = ns; current != null && !current.IsGlobalNamespace; current = NormalizeNamespace(current.ContainingNamespace, compilation))
        {
            if (!target.Add(current))
                break;
        }
    }

    private static bool ShouldRenameNamespace(
        INamespaceSymbol ns,
        CSharpCompilation compilation,
        ObfySettings allSettings,
        HashSet<INamespaceSymbol> preservedNamespaces,
        HashSet<INamespaceSymbol> namespacesWithIncludedTypes)
    {
        if (ns.IsGlobalNamespace)
            return false;

        if (!IsSourceOnlyNamespace(ns, compilation))
            return false;

        if (preservedNamespaces.Contains(ns))
            return false;

        var fullName = ns.ToDisplayString();
        if (allSettings.Exclusions.Namespaces.Any(p => WildcardMatcher.IsMatch(fullName, p)))
            return false;

        if (allSettings.Inclusions.HasAny && !namespacesWithIncludedTypes.Contains(ns))
            return false;

        return true;
    }

    private static bool IsSourceOnlyNamespace(INamespaceSymbol ns, CSharpCompilation compilation)
    {
        if (ns.IsGlobalNamespace)
            return false;

        var merged = compilation.GetCompilationNamespace(ns) ?? ns;
        var constituents = merged.ConstituentNamespaces;
        if (constituents.IsEmpty)
            return merged.Locations.Length > 0 && merged.Locations.All(l => l.IsInSource);

        return constituents.All(c => SymbolEqualityComparer.Default.Equals(c.ContainingAssembly, compilation.Assembly));
    }

    private static string SymbolMapDisplay(ISymbol symbol) =>
        symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol
            ? $"{symbol.ContainingSymbol?.ToDisplayString()}.{symbol.Name}"
            : symbol.ToDisplayString();

    private static void MapContainingTypeName(
        SyntaxToken identifier,
        ISymbol? memberSymbol,
        Dictionary<ISymbol, string> renames,
        Dictionary<SyntaxToken, string> tokenRenames)
    {
        var type = memberSymbol?.ContainingType?.OriginalDefinition;
        if (type != null && renames.TryGetValue(type, out var newName))
        {
            tokenRenames[identifier] = newName;
        }
    }

    private static bool TryGetDeclarationIdentifier(SyntaxNode node, SemanticModel model, out SyntaxToken token, out ISymbol? symbol)
    {
        token = default;
        symbol = null;

        switch (node)
        {
            case ClassDeclarationSyntax c: token = c.Identifier; break;
            case StructDeclarationSyntax s: token = s.Identifier; break;
            case InterfaceDeclarationSyntax i: token = i.Identifier; break;
            case EnumDeclarationSyntax e: token = e.Identifier; break;
            case RecordDeclarationSyntax r: token = r.Identifier; break;
            case DelegateDeclarationSyntax d: token = d.Identifier; break;
            case TypeParameterSyntax tp: token = tp.Identifier; break;
            case MethodDeclarationSyntax m: token = m.Identifier; break;
            case LocalFunctionStatementSyntax lf: token = lf.Identifier; break;
            case PropertyDeclarationSyntax p: token = p.Identifier; break;
            case EventDeclarationSyntax ev: token = ev.Identifier; break;
            case ParameterSyntax pa: token = pa.Identifier; break;
            case VariableDeclaratorSyntax v: token = v.Identifier; break;
            case ForEachStatementSyntax fe: token = fe.Identifier; break;
            case CatchDeclarationSyntax cd when cd.Identifier.IsKind(SyntaxKind.IdentifierToken): token = cd.Identifier; break;
            case SingleVariableDesignationSyntax svd: token = svd.Identifier; break;
            case FromClauseSyntax fc: token = fc.Identifier; break;
            case LetClauseSyntax lc: token = lc.Identifier; break;
            case JoinClauseSyntax jc: token = jc.Identifier; break;
            case JoinIntoClauseSyntax jic: token = jic.Identifier; break;
            case QueryContinuationSyntax qc: token = qc.Identifier; break;
            default: return false;
        }

        if (!token.IsKind(SyntaxKind.IdentifierToken))
            return false;

        symbol = model.GetDeclaredSymbol(node);
        return symbol != null;
    }

    private static bool ShouldRenameDeclaration(
        SyntaxNode node,
        ISymbol symbol,
        SymbolRenamingSettings settings,
        SourceScope scope,
        HashSet<ISymbol> contractKeptInterfaceImpls)
    {
        switch (node)
        {
            case BaseTypeDeclarationSyntax:
            case DelegateDeclarationSyntax:
                if (!settings.RenameTypes) return false;
                break;
            case TypeParameterSyntax:
                if (symbol is not ITypeParameterSymbol tp) return false;
                if (tp.DeclaringMethod != null)
                {
                    if (!settings.RenameMethods) return false;
                }
                else if (!settings.RenameTypes)
                {
                    return false;
                }
                break;
            case MethodDeclarationSyntax method:
                if (!settings.RenameMethods) return false;
                if (method.Identifier.Text == "Main") return false;
                break;
            case LocalFunctionStatementSyntax:
                if (!settings.RenameMethods) return false;
                break;
            case PropertyDeclarationSyntax:
                if (!settings.RenameProperties) return false;
                break;
            case EventDeclarationSyntax:
                if (!settings.RenameEvents) return false;
                break;
            case ParameterSyntax pa:
                if (IsPositionalRecordPropertyParameter(pa, symbol))
                {
                    if (!settings.RenameProperties || !settings.RenameParameters) return false;
                }
                else if (!settings.RenameParameters)
                {
                    return false;
                }
                break;
            case VariableDeclaratorSyntax v:
                if (v.Parent?.Parent is FieldDeclarationSyntax)
                {
                    if (!settings.RenameFields) return false;
                }
                else if (v.Parent?.Parent is EventFieldDeclarationSyntax)
                {
                    if (!settings.RenameEvents) return false;
                }
                else if (v.Parent?.Parent is not (LocalDeclarationStatementSyntax or ForStatementSyntax or UsingStatementSyntax or FixedStatementSyntax))
                {
                    return false;
                }
                break;
            case ForEachStatementSyntax:
            case CatchDeclarationSyntax:
                break;
            case SingleVariableDesignationSyntax:
                if (symbol is not ILocalSymbol) return false;
                break;
            case FromClauseSyntax:
            case LetClauseSyntax:
            case JoinClauseSyntax:
            case JoinIntoClauseSyntax:
            case QueryContinuationSyntax:
                if (symbol is not IRangeVariableSymbol) return false;
                break;
            default:
                return false;
        }

        return IsRenamable(symbol, settings, scope, contractKeptInterfaceImpls);
    }

    private static bool IsPositionalRecordPropertyParameter(ParameterSyntax pa, ISymbol symbol) =>
        FindPositionalRecordProperty(pa, symbol) != null;

    private static IPropertySymbol? FindPositionalRecordProperty(ParameterSyntax pa, ISymbol symbol)
    {
        if (pa.Parent is not ParameterListSyntax ||
            pa.Parent.Parent is not RecordDeclarationSyntax ||
            symbol is not IParameterSymbol param ||
            param.ContainingType is not { } recordType)
        {
            return null;
        }

        // In Roslyn, positional record properties have IsImplicitlyDeclared == false and their
        // DeclaringSyntaxReferences point to the ParameterSyntax in the record parameter list.
        foreach (var member in recordType.GetMembers(param.Name))
        {
            if (member is IPropertySymbol property &&
                property.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == pa.SyntaxTree && r.Span == pa.Span))
            {
                return property;
            }
        }

        return null;
    }

    private static bool ShouldRenameRecordProperty(
        IPropertySymbol property,
        SymbolRenamingSettings settings,
        SourceScope scope,
        HashSet<ISymbol> contractKeptInterfaceImpls)
    {
        if (!settings.RenameProperties || !settings.RenameParameters)
            return false;

        return IsRenamable(property, settings, scope, contractKeptInterfaceImpls, allowImplicitlyDeclared: true);
    }

    private static bool IsRenamable(
        ISymbol symbol,
        SymbolRenamingSettings settings,
        SourceScope scope,
        HashSet<ISymbol> contractKeptInterfaceImpls,
        bool allowImplicitlyDeclared = false)
    {
        // Never rename anything not declared in the source (framework/metadata symbols).
        if (!symbol.Locations.Any(l => l.IsInSource))
            return false;

        // Never rename implicitly declared members (auto-property backing fields, record members, ...),
        // unless checking a record positional parameter's synthesized backing property.
        if (!allowImplicitlyDeclared && symbol.IsImplicitlyDeclared)
            return false;

        // Leave Obfy's own injected runtime helpers and their members untouched.
        if (IsInjectedObfyHelper(symbol))
            return false;

        // Only ordinary methods and local functions are renamable directly; constructors follow
        // their type, and operators and accessors must keep their compiler-mandated names.
        if (symbol is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.LocalFunction) })
            return false;

        // C# duck-typed compiler pattern members (foreach, await, deconstruction, LINQ query syntax, etc.)
        // are looked up by exact name rather than interface/override dispatch.
        if (symbol is (IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol) &&
            CompilerPatternMembers.Contains(symbol.Name))
        {
            return false;
        }

        // Renaming an override, virtual/abstract member, or interface implementation would break the
        // contract with the base type or interface. Events follow the same rule (an event that
        // implements INotifyPropertyChanged.PropertyChanged must keep its name).
        if (symbol is IMethodSymbol or IPropertySymbol or IEventSymbol &&
            IsContractKeptMember(symbol, contractKeptInterfaceImpls))
        {
            return false;
        }

        // Keep parameter names on methods/indexers that override or implement a base/interface/virtual contract.
        if (symbol is IParameterSymbol parameter && HasContractKeptContainingMember(parameter, contractKeptInterfaceImpls))
            return false;

        // Check ObfuscationAttribute exclusions (and record unknown-feature warnings) before public API
        // filtering so invalid Feature names are always surfaced.
        if (scope.IsExcludedByAttribute(symbol, ObfuscationFeature.Renaming))
            return false;

        if (symbol is ITypeParameterSymbol { DeclaringMethod: { } declaringMethod } &&
            scope.IsExcludedByAttribute(declaringMethod, ObfuscationFeature.Renaming))
        {
            return false;
        }

        // Preserve the externally visible API surface if requested.
        if (settings.PreservePublicApi && IsExternallyVisible(symbol))
            return false;

        // Exclusions: an excluded namespace, type name or attribute protects the type and everything in
        // it; excluded method names protect those methods.
        if (scope.IsExcluded(symbol))
            return false;
        if (symbol.Kind == SymbolKind.Method && scope.IsMethodNameExcluded(symbol))
            return false;

        // Allow-list: only matching types (and their members) and matching methods are candidates.
        var methodNameCounts = symbol is IMethodSymbol or IParameterSymbol or ILocalSymbol or IRangeVariableSymbol or ITypeParameterSymbol { DeclaringMethod: not null };
        if (!scope.IsIncluded(symbol, methodNameCounts))
            return false;

        // Public instance properties of XAML-bindable types are looked up by name from markup.
        if (settings.PreserveXaml &&
            symbol is IPropertySymbol { DeclaredAccessibility: Accessibility.Public, IsStatic: false } &&
            symbol.ContainingType is { } owner &&
            LooksLikeXamlBindable(owner))
        {
            return false;
        }

        return true;
    }

    private static bool IsInjectedObfyHelper(ISymbol symbol)
    {
        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false } containingNs
            ? containingNs.ToDisplayString()
            : null;
        if (ns == "Obfy.Runtime" || (ns != null && ns.StartsWith("Obfy.Runtime.", StringComparison.Ordinal)))
            return true;

        for (var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
             type != null;
             type = type.ContainingType)
        {
            if (type.Name.StartsWith("__Obfy", StringComparison.Ordinal))
                return true;
        }

        return symbol.Name.StartsWith("__Obfy", StringComparison.Ordinal);
    }

    private static bool HasContractKeptContainingMember(
        IParameterSymbol parameter,
        HashSet<ISymbol> contractKeptInterfaceImpls) => parameter.ContainingSymbol switch
    {
        IMethodSymbol method => IsContractKeptMember(method, contractKeptInterfaceImpls),
        IPropertySymbol property => IsContractKeptMember(property, contractKeptInterfaceImpls),
        _ => false
    };

    private static bool IsContractKeptMember(ISymbol symbol, HashSet<ISymbol> contractKeptInterfaceImpls)
    {
        // Delegate.Invoke is marked virtual in metadata, but delegates are sealed and cannot be overridden;
        // public delegate parameters are still preserved by IsExternallyVisible when PreservePublicApi is true.
        if (symbol is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke })
            return false;
        if (symbol.IsOverride || symbol.IsVirtual || symbol.IsAbstract)
            return true;
        if (symbol.ContainingType?.TypeKind == TypeKind.Interface)
            return true;
        if (symbol is IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 } or
            IPropertySymbol { ExplicitInterfaceImplementations.Length: > 0 } or
            IEventSymbol { ExplicitInterfaceImplementations.Length: > 0 })
        {
            return true;
        }

        return contractKeptInterfaceImpls.Contains(symbol.OriginalDefinition);
    }

    /// <summary>
    /// Heuristic for XAML-bindable types, mirroring the assembly renamer: a name ending in ViewModel or
    /// View, INotifyPropertyChanged, a DependencyProperty field, or a DependencyObject base. WPF bases
    /// usually do not resolve here, so the name checks carry most of the weight.
    /// </summary>
    private static bool LooksLikeXamlBindable(INamedTypeSymbol type)
    {
        if (type.Name.EndsWith("ViewModel", StringComparison.OrdinalIgnoreCase) ||
            type.Name.EndsWith("View", StringComparison.OrdinalIgnoreCase))
            return true;

        if (type.AllInterfaces.Any(i => i.Name.Contains("INotifyPropertyChanged", StringComparison.Ordinal)))
            return true;

        for (var current = type; current != null; current = current.BaseType)
        {
            if (current.Name.Contains("DependencyObject", StringComparison.Ordinal))
                return true;
            if (current.GetMembers().OfType<IFieldSymbol>().Any(f => f.Type.Name == "DependencyProperty"))
                return true;
        }

        return false;
    }

    private static bool IsExternallyVisible(ISymbol symbol)
    {
        if (symbol is ILocalSymbol or IRangeVariableSymbol)
            return false;

        // A parameter's or type parameter's visibility follows its containing symbol, except
        // lambdas and local functions are never part of the external API surface.
        var current = symbol is IParameterSymbol or ITypeParameterSymbol ? symbol.ContainingSymbol : symbol;

        while (current != null && current.Kind != SymbolKind.Namespace)
        {
            if (current is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
                return false;

            switch (current.DeclaredAccessibility)
            {
                case Accessibility.Public:
                case Accessibility.Protected:
                case Accessibility.ProtectedOrInternal:
                case Accessibility.NotApplicable:
                    break; // visible (or not access-controlled) at this level; keep checking containers
                default:
                    return false; // private/internal somewhere in the chain -> not externally visible
            }

            current = current.ContainingSymbol;
        }

        return true;
    }

    private static void CountDeclaration(ISymbol symbol, ObfuscationStatistics stats)
    {
        switch (symbol.Kind)
        {
            case SymbolKind.NamedType:
            case SymbolKind.TypeParameter:
                stats.TypesRenamed++;
                break;
            case SymbolKind.Method:
                stats.MethodsRenamed++;
                break;
            case SymbolKind.Property:
                stats.PropertiesRenamed++;
                break;
            case SymbolKind.Field:
                stats.FieldsRenamed++;
                break;
            case SymbolKind.Parameter:
            case SymbolKind.Local:
            case SymbolKind.RangeVariable:
                stats.ParametersRenamed++;
                break;
            case SymbolKind.Event:
                stats.EventsRenamed++;
                break;
            case SymbolKind.Namespace:
                stats.NamespacesRenamed++;
                break;
        }
    }

    /// <summary>
    /// Rewrites a fixed set of identifier tokens (identified by position within one tree) to new
    /// names. Only the tokens chosen via the semantic model are changed; every other token is left
    /// exactly as it was.
    /// </summary>
    private sealed class TokenRenamingRewriter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<SyntaxToken, string> _tokenRenames;
        private readonly SemanticModel _model;

        public TokenRenamingRewriter(Dictionary<SyntaxToken, string> tokenRenames, SemanticModel model)
        {
            _tokenRenames = tokenRenames;
            _model = model;
        }

        public override SyntaxToken VisitToken(SyntaxToken token)
        {
            if (_tokenRenames.TryGetValue(token, out var newName))
            {
                return SyntaxFactory.Identifier(newName).WithTriviaFrom(token);
            }
            return base.VisitToken(token);
        }

        /// <summary>
        /// <c>new { p.Name }</c> names its member after the property. When the property is renamed, the
        /// member would be renamed with it and break every <c>x.Name</c> consumer (and change what a
        /// serializer writes), so the original name is spelled out: <c>new { Name = p.A }</c>.
        /// </summary>
        public override SyntaxNode? VisitAnonymousObjectMemberDeclarator(AnonymousObjectMemberDeclaratorSyntax node)
        {
            if (node.NameEquals == null &&
                InferredNameToken(node.Expression) is { } token &&
                _tokenRenames.ContainsKey(token))
            {
                var expression = (ExpressionSyntax)Visit(node.Expression)!;
                var nameEquals = SyntaxFactory.NameEquals(
                    SyntaxFactory.IdentifierName(CreateUnrenamedIdentifier(token, expression.GetLeadingTrivia()))
                        .WithTrailingTrivia(SyntaxFactory.Space),
                    SyntaxFactory.Token(SyntaxKind.EqualsToken).WithTrailingTrivia(SyntaxFactory.Space));
                return node.WithNameEquals(nameEquals).WithExpression(expression.WithoutLeadingTrivia());
            }

            return base.VisitAnonymousObjectMemberDeclarator(node);
        }

        /// <summary>
        /// Same for tuples: <c>(p.Name, p.Age)</c> infers element names. Elements whose inferred name
        /// would not apply anyway (a duplicate, or a reserved name such as Item1) are left alone.
        /// </summary>
        public override SyntaxNode? VisitTupleExpression(TupleExpressionSyntax node)
        {
            var inferred = node.Arguments
                .Select(a => a.NameColon == null ? InferredNameToken(a.Expression) : null)
                .ToList();

            var explicitNames = node.Arguments
                .Where(a => a.NameColon != null)
                .Select(a => a.NameColon!.Name.Identifier.ValueText)
                .ToHashSet(StringComparer.Ordinal);

            var isDeconstruction = IsDeconstructionTuple(node);
            var targetTuple = !isDeconstruction ? GetTargetTupleType(node) : null;
            var arguments = new List<ArgumentSyntax>(node.Arguments.Count);
            var changed = false;

            for (var i = 0; i < node.Arguments.Count; i++)
            {
                var argument = node.Arguments[i];
                if (!isDeconstruction &&
                    inferred[i] is { } nameToken &&
                    _tokenRenames.ContainsKey(nameToken) &&
                    CanNameTupleElement(nameToken.ValueText, i, inferred, explicitNames, targetTuple))
                {
                    var expression = (ExpressionSyntax)Visit(argument.Expression)!;
                    var nameColon = SyntaxFactory.NameColon(
                        SyntaxFactory.IdentifierName(CreateUnrenamedIdentifier(nameToken, expression.GetLeadingTrivia())),
                        SyntaxFactory.Token(SyntaxKind.ColonToken).WithTrailingTrivia(SyntaxFactory.Space));
                    arguments.Add(argument.WithNameColon(nameColon).WithExpression(expression.WithoutLeadingTrivia()));
                    changed = true;
                }
                else
                {
                    arguments.Add((ArgumentSyntax)Visit(argument)!);
                }
            }

            return changed
                ? node.WithArguments(SyntaxFactory.SeparatedList(arguments, node.Arguments.GetSeparators()))
                : base.VisitTupleExpression(node);
        }

        private static bool IsDeconstructionTuple(TupleExpressionSyntax node)
        {
            SyntaxNode current = node;
            while (true)
            {
                if (current.Parent is ArgumentSyntax arg && arg.Parent is TupleExpressionSyntax parentTuple)
                    current = parentTuple;
                else if (current.Parent is ParenthesizedExpressionSyntax paren)
                    current = paren;
                else
                    break;
            }

            if (current.Parent is not AssignmentExpressionSyntax assignment)
                return false;

            if (assignment.Left == current)
                return true;

            return assignment.Right == current &&
                   assignment.Left is TupleExpressionSyntax or DeclarationExpressionSyntax;
        }

        private INamedTypeSymbol? GetTargetTupleType(TupleExpressionSyntax node)
        {
            var converted = _model.GetTypeInfo(node).ConvertedType;
            if (converted is INamedTypeSymbol
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                    TypeArguments: [INamedTypeSymbol underlying]
                })
            {
                converted = underlying;
            }

            return converted is INamedTypeSymbol { IsTupleType: true } tuple ? tuple : null;
        }

        private static SyntaxToken CreateUnrenamedIdentifier(SyntaxToken original, SyntaxTriviaList leadingTrivia) =>
            SyntaxFactory.Identifier(
                leadingTrivia,
                SyntaxKind.IdentifierToken,
                original.Text,
                original.ValueText,
                SyntaxTriviaList.Empty);

        private static bool CanNameTupleElement(
            string name,
            int index,
            List<SyntaxToken?> inferred,
            HashSet<string> explicitNames,
            INamedTypeSymbol? targetTuple)
        {
            if (explicitNames.Contains(name))
                return false;

            // Only emit explicit NameColon when the target tuple type keeps that element name;
            // otherwise Roslyn raises warning CS8123 ("tuple element name is ignored").
            if (targetTuple != null &&
                (index >= targetTuple.TupleElements.Length ||
                 !string.Equals(targetTuple.TupleElements[index].Name, name, StringComparison.Ordinal)))
            {
                return false;
            }

            // Two elements inferring the same name get no names at all.
            for (var i = 0; i < inferred.Count; i++)
            {
                if (i != index && inferred[i] is { } other && other.ValueText == name)
                    return false;
            }

            // Item1, Rest and the object members cannot be used as inferred element names.
            var reservedItem = name.StartsWith("Item", StringComparison.Ordinal) &&
                               name.Length > 4 && name.Skip(4).All(char.IsDigit);
            return !(reservedItem || name is "Rest" or "ToString" or "GetHashCode" or "Equals" or "GetType");
        }

        /// <summary>The identifier C# infers a member or element name from: x, a.x or a?.x.</summary>
        private static SyntaxToken? InferredNameToken(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax name => name.Identifier,
            MemberAccessExpressionSyntax { Name: IdentifierNameSyntax name } => name.Identifier,
            MemberBindingExpressionSyntax { Name: IdentifierNameSyntax name } => name.Identifier,
            ConditionalAccessExpressionSyntax access => InferredNameToken(access.WhenNotNull),
            _ => null
        };
    }
}
