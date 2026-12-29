using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Source;

/// <summary>
/// Obfuscates control flow in C# source code using Roslyn.
/// </summary>
public class SourceControlFlowObfuscator : IObfuscator
{
    private readonly ILogger<SourceControlFlowObfuscator> _logger;

    public SourceControlFlowObfuscator(ILogger<SourceControlFlowObfuscator> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "SourceControlFlow";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.ControlFlow;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.SourceCode;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.ControlFlow.Enabled;

    /// <inheritdoc/>
    public async Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var compilation = context.RequireCompilation();
        var settings = context.Settings.ControlFlow;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting source control flow obfuscation with mode {Mode}", settings.Mode);

        try
        {
            var newTrees = new List<SyntaxTree>();
            var scope = new SourceScope(context.Settings, context.Warnings);
            scope.WarnIfInclusionsMatchedNothing(compilation, context.Warnings);

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                var model = compilation.GetSemanticModel(tree);
                var rewriter = new ControlFlowRewriter(settings, model, scope);
                var newRoot = rewriter.Visit(root);

                stats.MethodsControlFlowObfuscated += rewriter.MethodsObfuscated;

                newTrees.Add(rewriter.MethodsObfuscated > 0
                    ? CSharpSyntaxTree.Create(
                        (CSharpSyntaxNode)newRoot,
                        options: tree.Options as CSharpParseOptions,
                        path: tree.FilePath,
                        encoding: tree.Encoding)
                    : tree);
            }

            var newCompilation = compilation
                .RemoveAllSyntaxTrees()
                .AddSyntaxTrees(newTrees);
            context.Compilation = newCompilation;

            if (stats.MethodsControlFlowObfuscated > 0)
            {
                SourceOutputCheck.WarnOnNewErrors(
                    "Source control flow", compilation, newCompilation, context.Warnings, cancellationToken);
            }

            _logger.LogInformation("Obfuscated control flow in {Count} methods", stats.MethodsControlFlowObfuscated);

            return ObfuscationResult.Successful(stats);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Source control flow obfuscation failed ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Source control flow obfuscation failed: {ex.Message}", ex);
        }
    }

    private class ControlFlowRewriter : CSharpSyntaxRewriter
    {
        private readonly ControlFlowSettings _settings;
        private readonly SemanticModel _model;
        private readonly SourceScope _scope;
        private readonly Random _random = ObfyRandom.CreateRandom();
        private int _tickCounter;
        private int _predicateCounter;

        public int MethodsObfuscated { get; private set; }

        public ControlFlowRewriter(ControlFlowSettings settings, SemanticModel model, SourceScope scope)
        {
            _settings = settings;
            _model = model;
            _scope = scope;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (node.Body == null || node.Body.Statements.Count < 3)
                return base.VisitMethodDeclaration(node);

            if (SourceRuntimeHelper.IsInsideObfyHelper(node))
                return base.VisitMethodDeclaration(node);

            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol != null && _scope.IsExcludedByAttribute(symbol, ObfuscationFeature.ControlFlow))
                return base.VisitMethodDeclaration(node);

            if (!_scope.Allows(symbol))
                return base.VisitMethodDeclaration(node);

            if (_settings.Intensity <= 0)
                return base.VisitMethodDeclaration(node);

            // Value-returning methods need a terminal statement after the switch dispatcher's loop,
            // or the compiler reports CS0161 ("not all code paths return a value").
            var needsReturnValue = MethodNeedsReturnValue(node);
            var usedNames = CollectIdentifierNames(node);

            // Apply control flow obfuscation based on mode without squaring Intensity across
            // both method-level and statement-level rolls.
            BlockSyntax newBody;
            switch (_settings.Mode)
            {
                case ControlFlowMode.OpaquePredicate:
                    newBody = InsertOpaquePredicates(node.Body, usedNames);
                    break;
                case ControlFlowMode.Switch:
                    if (_random.Next(100) >= _settings.Intensity)
                        return base.VisitMethodDeclaration(node);

                    var switched = ConvertToSwitchDispatcher(node, needsReturnValue, usedNames);
                    newBody = switched != node.Body
                        ? switched
                        : InsertOpaquePredicates(node.Body, usedNames);
                    break;
                case ControlFlowMode.Combined:
                    var flattened = _random.Next(100) < _settings.Intensity
                        ? ConvertToSwitchDispatcher(node, needsReturnValue, usedNames)
                        : node.Body;
                    newBody = InsertOpaquePredicates(flattened, usedNames);
                    break;
                default:
                    newBody = node.Body;
                    break;
            }

            if (newBody != node.Body)
            {
                MethodsObfuscated++;
                return node.WithBody(newBody);
            }

            return base.VisitMethodDeclaration(node);
        }

        private static HashSet<string> CollectIdentifierNames(MethodDeclarationSyntax method)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in method.DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.IdentifierToken))
                    names.Add(token.ValueText);
            }

            return names;
        }

        private string NextTickVariableName(HashSet<string> usedNames)
        {
            string name;
            do
            {
                name = $"__obfyTick_{++_tickCounter}";
            } while (!usedNames.Add(name));

            return name;
        }

        private BlockSyntax InsertOpaquePredicates(BlockSyntax body, HashSet<string> usedNames)
        {
            var newStatements = new List<StatementSyntax>();
            var transformedAny = false;

            foreach (var statement in body.Statements)
            {
                // Randomly insert opaque predicates based on intensity
                if (CanWrapInPredicate(statement) && _random.Next(100) < _settings.Intensity)
                {
                    newStatements.Add(CreateOpaquePredicate(statement, usedNames));
                    transformedAny = true;
                }
                else
                {
                    newStatements.Add(statement);
                }
            }

            // Ensure at least one wrappable statement is transformed if intensity > 0
            if (!transformedAny && _settings.Intensity > 0)
            {
                for (var i = 0; i < newStatements.Count; i++)
                {
                    if (CanWrapInPredicate(newStatements[i]))
                    {
                        newStatements[i] = CreateOpaquePredicate(newStatements[i], usedNames);
                        transformedAny = true;
                        break;
                    }
                }
            }

            // Nothing eligible was wrapped — return the original body so we don't churn it needlessly.
            return transformedAny ? body.WithStatements(SyntaxFactory.List(newStatements)) : body;
        }

        /// <summary>
        /// Wrapping a statement in an <c>if</c> block moves it into a nested scope. Local declarations,
        /// local functions and labels are scope-sensitive: wrapping them would hide the declared name
        /// (or label) from the rest of the method and fail to compile. Such statements are left as-is.
        /// </summary>
        private static bool CanWrapInPredicate(StatementSyntax statement)
        {
            if (statement is LocalDeclarationStatementSyntax or LocalFunctionStatementSyntax or LabeledStatementSyntax)
                return false;

            // `out var`, pattern variables (`is string s`, `is not string s`), local functions and nested
            // labels are scoped to the enclosing block; a nested predicate block would hide them.
            return !statement.DescendantNodes().Any(n =>
                n is DeclarationExpressionSyntax
                    or SingleVariableDesignationSyntax
                    or LocalFunctionStatementSyntax
                    or LabeledStatementSyntax);
        }

        private bool MethodNeedsReturnValue(MethodDeclarationSyntax method)
        {
            var symbol = _model.GetDeclaredSymbol(method);
            if (symbol != null)
            {
                if (symbol.ReturnsVoid || symbol.ReturnType.SpecialType == SpecialType.System_Void)
                    return false;

                if (symbol.IsAsync && IsNonGenericAsyncTaskLike(symbol.ReturnType))
                    return false;

                return true;
            }

            // Syntactic fallback if the semantic symbol is unavailable.
            if (method.ReturnType is PredefinedTypeSyntax predefined &&
                predefined.Keyword.IsKind(SyntaxKind.VoidKeyword))
            {
                return false;
            }

            if (method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)))
            {
                var returnType = method.ReturnType.ToString();
                if (returnType is "Task" or "ValueTask" ||
                    returnType.EndsWith(".Task", StringComparison.Ordinal) ||
                    returnType.EndsWith(".ValueTask", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsNonGenericAsyncTaskLike(ITypeSymbol returnType)
        {
            if (returnType is not INamedTypeSymbol named || named.Arity != 0)
                return false;

            if (named.Name is "Task" or "ValueTask" &&
                named.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
            {
                return true;
            }

            return named.GetAttributes().Any(attr =>
                attr.AttributeClass?.Name == "AsyncMethodBuilderAttribute" &&
                attr.AttributeClass.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices");
        }

        // Each predicate reads a non-constant runtime property ONCE into a fresh local and evaluates
        // an always-true 32-bit identity without overflow (even under checked arithmetic).
        // The shell is parsed from text (not built with SyntaxFactory) so that it carries real
        // whitespace: factory nodes print as "thrownew" and "int__state" when written to a file.
        private const string OriginalMarker = "__obfyOriginal";

        private static string BuildOpaquePredicateShell(string tickVar, int variant) => variant switch
        {
            0 => $$"""
                {
                    int {{tickVar}} = global::System.Environment.TickCount;
                    if (unchecked({{tickVar}} * ({{tickVar}} + 1)) % 2 == 0)
                    {
                        __obfyOriginal;
                    }
                    else
                    {
                        throw new global::System.InvalidOperationException();
                    }
                }
                """,
            1 => $$"""
                {
                    int {{tickVar}} = global::System.Environment.ProcessorCount;
                    if (({{tickVar}} | 1) != 0)
                    {
                        __obfyOriginal;
                    }
                    else
                    {
                        throw new global::System.InvalidOperationException();
                    }
                }
                """,
            2 => $$"""
                {
                    int {{tickVar}} = global::System.Environment.CurrentManagedThreadId;
                    if (({{tickVar}} | ~{{tickVar}}) == -1)
                    {
                        __obfyOriginal;
                    }
                    else
                    {
                        throw new global::System.InvalidOperationException();
                    }
                }
                """,
            _ => $$"""
                {
                    int {{tickVar}} = global::System.GC.MaxGeneration;
                    if (({{tickVar}} & 0x7FFFFFFF) >= 0)
                    {
                        __obfyOriginal;
                    }
                    else
                    {
                        throw new global::System.InvalidOperationException();
                    }
                }
                """
        };

        private StatementSyntax CreateOpaquePredicate(StatementSyntax originalStatement, HashSet<string> usedNames)
        {
            var tickVar = NextTickVariableName(usedNames);
            var variant = (_predicateCounter++ & int.MaxValue) % 4;
            var shell = (BlockSyntax)SyntaxFactory.ParseStatement(BuildOpaquePredicateShell(tickVar, variant));
            var marker = shell.DescendantNodes().OfType<ExpressionStatementSyntax>()
                .Single(e => e.Expression is IdentifierNameSyntax { Identifier.ValueText: OriginalMarker });

            // The leading and trailing trivia of the original statement (comments, #if/#endif pairs,
            // line breaks) stays around the wrapper, where it was.
            var leading = originalStatement.GetLeadingTrivia();
            var trailing = originalStatement.GetTrailingTrivia();
            var inner = originalStatement
                .WithLeadingTrivia(SyntaxFactory.Whitespace(" "))
                .WithTrailingTrivia(SyntaxFactory.Whitespace(" "));

            var wrapped = originalStatement is BlockSyntax
                ? shell.ReplaceNode(marker.Parent!, inner)
                : shell.ReplaceNode(marker, inner);

            return wrapped.WithLeadingTrivia(leading).WithTrailingTrivia(trailing);
        }

        private static readonly SymbolDisplayFormat FullyQualifiedTypeFormat =
            SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
                SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        private readonly record struct HoistedLocal(string TypeText, string IdentifierText, bool UseNullForgiving);

        private readonly record struct FlattenedCaseEntry(StatementSyntax Original, StatementSyntax InCase);

        private bool CanFlattenAndPlan(
            MethodDeclarationSyntax method,
            BlockSyntax body,
            out List<HoistedLocal> hoistedLocals,
            out List<FlattenedCaseEntry> caseEntries)
        {
            hoistedLocals = new List<HoistedLocal>();
            caseEntries = new List<FlattenedCaseEntry>();

            // #if/#endif pairs would end up in different switch sections.
            if (body.DescendantTrivia().Any(t => t.IsDirective))
                return false;

            var declarationCounts = CountDeclarations(body);
            var typeParameterNames = CollectTypeParameterNames(method);
            var languageVersion = (body.SyntaxTree.Options as CSharpParseOptions)?.LanguageVersion ?? LanguageVersion.Default;
            var nullableWarningsEnabled =
                _model.GetNullableContext(method.SpanStart).WarningsEnabled() ||
                _model.GetNullableContext(body.OpenBraceToken.SpanStart).WarningsEnabled();
            var allowNullForgiving =
                nullableWarningsEnabled ||
                languageVersion == LanguageVersion.Default ||
                languageVersion >= LanguageVersion.CSharp8;
            var nullableFlowSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            if (nullableWarningsEnabled && _model.GetDeclaredSymbol(method) is { } methodSymbol)
            {
                foreach (var param in methodSymbol.Parameters)
                {
                    if (!param.Type.IsValueType && param.Type.NullableAnnotation == NullableAnnotation.Annotated)
                        nullableFlowSymbols.Add(param);
                }
            }

            for (var i = 0; i < body.Statements.Count; i++)
            {
                var statement = body.Statements[i];
                if (statement is ReturnStatementSyntax)
                {
                    if (i != body.Statements.Count - 1)
                        return false;
                    if (HasDisallowedNestedConstructs(statement))
                        return false;

                    caseEntries.Add(new FlattenedCaseEntry(statement, statement));
                    continue;
                }

                if (statement is LocalDeclarationStatementSyntax localDecl)
                {
                    if (HasDisallowedNestedConstructs(localDecl))
                        return false;

                    if (!TryPlanHoist(
                            body,
                            localDecl,
                            declarationCounts,
                            typeParameterNames,
                            allowNullForgiving,
                            nullableWarningsEnabled,
                            nullableFlowSymbols,
                            hoistedLocals,
                            out var inCaseStatement))
                    {
                        return false;
                    }

                    if (inCaseStatement != null)
                        caseEntries.Add(new FlattenedCaseEntry(localDecl, inCaseStatement));
                    continue;
                }

                if (statement is LocalFunctionStatementSyntax
                    or BreakStatementSyntax
                    or ContinueStatementSyntax
                    or GotoStatementSyntax
                    or LabeledStatementSyntax
                    or SwitchStatementSyntax
                    or WhileStatementSyntax
                    or ForStatementSyntax
                    or CommonForEachStatementSyntax
                    or DoStatementSyntax
                    or TryStatementSyntax
                    or UsingStatementSyntax
                    or LockStatementSyntax
                    or CheckedStatementSyntax
                    or UnsafeStatementSyntax
                    or YieldStatementSyntax
                    or FixedStatementSyntax)
                {
                    return false;
                }

                if (HasDisallowedNestedConstructs(statement))
                    return false;

                caseEntries.Add(new FlattenedCaseEntry(statement, statement));
            }

            if (caseEntries.Count < 2)
                return false;

            if (nullableWarningsEnabled &&
                nullableFlowSymbols.Count > 0 &&
                HasCrossStatementNullableFlow(caseEntries, nullableFlowSymbols))
            {
                return false;
            }

            return true;
        }

        // Declaration expressions (`out var x`), pattern variables, nested local functions and labels
        // can introduce names or jumps across case sections. Nested LocalDeclarationStatementSyntax inside
        // an inner block (`if { int y = 1; }`) stays scoped to its block within a single case section.
        private static bool HasDisallowedNestedConstructs(SyntaxNode node) =>
            node.DescendantNodes().Any(static n =>
                n is BreakStatementSyntax
                    or ContinueStatementSyntax
                    or GotoStatementSyntax
                    or YieldStatementSyntax
                    or LocalFunctionStatementSyntax
                    or DeclarationExpressionSyntax
                    or SingleVariableDesignationSyntax
                    or LabeledStatementSyntax);

        private static Dictionary<string, int> CountDeclarations(BlockSyntax body)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var node in body.DescendantNodes())
            {
                string? name = node switch
                {
                    VariableDeclaratorSyntax v => v.Identifier.ValueText,
                    SingleVariableDesignationSyntax d => d.Identifier.ValueText,
                    ParameterSyntax p => p.Identifier.ValueText,
                    ForEachStatementSyntax f => f.Identifier.ValueText,
                    CatchDeclarationSyntax c when !c.Identifier.IsKind(SyntaxKind.None) => c.Identifier.ValueText,
                    FromClauseSyntax q => q.Identifier.ValueText,
                    LetClauseSyntax q => q.Identifier.ValueText,
                    JoinClauseSyntax q => q.Identifier.ValueText,
                    JoinIntoClauseSyntax q => q.Identifier.ValueText,
                    QueryContinuationSyntax q => q.Identifier.ValueText,
                    LocalFunctionStatementSyntax lf => lf.Identifier.ValueText,
                    _ => null
                };

                if (!string.IsNullOrEmpty(name))
                    counts[name] = counts.GetValueOrDefault(name) + 1;
            }

            return counts;
        }

        private HashSet<string> CollectTypeParameterNames(MethodDeclarationSyntax method)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (_model.GetDeclaredSymbol(method) is not IMethodSymbol symbol)
                return names;

            foreach (var tp in symbol.TypeParameters)
                names.Add(tp.Name);

            for (var type = symbol.ContainingType; type != null; type = type.ContainingType)
            {
                foreach (var tp in type.TypeParameters)
                    names.Add(tp.Name);
            }

            return names;
        }

        private bool TryPlanHoist(
            BlockSyntax body,
            LocalDeclarationStatementSyntax localDecl,
            Dictionary<string, int> declarationCounts,
            HashSet<string> typeParameterNames,
            bool allowNullForgiving,
            bool nullableWarningsEnabled,
            HashSet<ISymbol> nullableFlowSymbols,
            List<HoistedLocal> hoistedLocals,
            out StatementSyntax? inCaseStatement)
        {
            inCaseStatement = null;

            if (!localDecl.UsingKeyword.IsKind(SyntaxKind.None) ||
                !localDecl.AwaitKeyword.IsKind(SyntaxKind.None) ||
                localDecl.IsConst ||
                localDecl.Modifiers.Any(static m => m.IsKind(SyntaxKind.ConstKeyword) || m.IsKind(SyntaxKind.RefKeyword)))
            {
                return false;
            }

            if (localDecl.Declaration.Type is RefTypeSyntax or ScopedTypeSyntax ||
                localDecl.Declaration.Variables.Count == 0)
            {
                return false;
            }

            if (localDecl.DescendantNodes().Any(static n =>
                    n is StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax))
            {
                return false;
            }

            var assignments = new List<StatementSyntax>();
            foreach (var declarator in localDecl.Declaration.Variables)
            {
                if (declarator.ArgumentList != null ||
                    declarator.Initializer?.Value is InitializerExpressionSyntax)
                {
                    return false;
                }

                if (_model.GetDeclaredSymbol(declarator) is not ILocalSymbol localSymbol ||
                    localSymbol.IsRef ||
                    localSymbol.IsConst ||
                    localSymbol.IsFixed ||
                    !IsHoistableType(localSymbol.Type))
                {
                    return false;
                }

                var keyName = declarator.Identifier.ValueText;
                if (!declarationCounts.TryGetValue(keyName, out var declCount) ||
                    declCount != 1 ||
                    typeParameterNames.Contains(keyName))
                {
                    return false;
                }

                var hoistedType = localSymbol.Type;
                if (localDecl.Declaration.Type.IsVar &&
                    !hoistedType.IsValueType &&
                    hoistedType.NullableAnnotation == NullableAnnotation.Annotated &&
                    declarator.Initializer is not null &&
                    _model.GetTypeInfo(declarator.Initializer.Value).Nullability.FlowState == NullableFlowState.NotNull &&
                    !IsLocalWrittenAfterDeclaration(body, localSymbol))
                {
                    hoistedType = hoistedType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                }

                if (nullableWarningsEnabled &&
                    !hoistedType.IsValueType &&
                    hoistedType.NullableAnnotation == NullableAnnotation.Annotated)
                {
                    nullableFlowSymbols.Add(localSymbol);
                }

                var typeText = hoistedType.ToDisplayString(FullyQualifiedTypeFormat);
                var useNullForgiving =
                    allowNullForgiving &&
                    !hoistedType.IsValueType &&
                    hoistedType.NullableAnnotation != NullableAnnotation.Annotated;

                hoistedLocals.Add(new HoistedLocal(typeText, declarator.Identifier.Text, useNullForgiving));

                if (declarator.Initializer != null)
                {
                    assignments.Add(CreateAssignmentStatement(declarator.Identifier.Text, declarator.Initializer.Value));
                }
            }

            if (assignments.Count == 1)
            {
                inCaseStatement = assignments[0]
                    .WithLeadingTrivia(localDecl.GetLeadingTrivia())
                    .WithTrailingTrivia(localDecl.GetTrailingTrivia());
            }
            else if (assignments.Count > 1)
            {
                var spaced = assignments
                    .Select(static a => a.WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space))
                    .ToList();
                inCaseStatement = SyntaxFactory.Block(SyntaxFactory.List(spaced))
                    .WithLeadingTrivia(localDecl.GetLeadingTrivia())
                    .WithTrailingTrivia(localDecl.GetTrailingTrivia());
            }

            return true;
        }

        private bool IsLocalWrittenAfterDeclaration(BlockSyntax body, ILocalSymbol localSymbol)
        {
            foreach (var node in body.DescendantNodes())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assign when IsWrittenTarget(assign.Left, localSymbol):
                    case PrefixUnaryExpressionSyntax pre when
                        (pre.IsKind(SyntaxKind.PreIncrementExpression) || pre.IsKind(SyntaxKind.PreDecrementExpression)) &&
                        IsWrittenTarget(pre.Operand, localSymbol):
                    case PostfixUnaryExpressionSyntax post when
                        (post.IsKind(SyntaxKind.PostIncrementExpression) || post.IsKind(SyntaxKind.PostDecrementExpression)) &&
                        IsWrittenTarget(post.Operand, localSymbol):
                    case ArgumentSyntax arg when
                        (arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)) &&
                        IsWrittenTarget(arg.Expression, localSymbol):
                    case RefExpressionSyntax refExpr when IsWrittenTarget(refExpr.Expression, localSymbol):
                        return true;
                }
            }

            return false;
        }

        private bool IsWrittenTarget(ExpressionSyntax target, ILocalSymbol local)
        {
            while (target is ParenthesizedExpressionSyntax paren)
                target = paren.Expression;

            switch (target)
            {
                case IdentifierNameSyntax id:
                    return SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(id).Symbol, local);
                case TupleExpressionSyntax tuple:
                    foreach (var arg in tuple.Arguments)
                    {
                        if (IsWrittenTarget(arg.Expression, local))
                            return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        private bool HasCrossStatementNullableFlow(
            List<FlattenedCaseEntry> caseEntries,
            HashSet<ISymbol> nullableFlowSymbols)
        {
            for (var i = 1; i < caseEntries.Count; i++)
            {
                var stmt = caseEntries[i].Original;
                foreach (var id in stmt.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    var sym = _model.GetSymbolInfo(id).Symbol;
                    if (sym is null || !nullableFlowSymbols.Contains(sym))
                        continue;

                    if (RequiresNonNullFlow(id) && !HasIntraStatementNullGuard(id, sym, stmt))
                        return true;
                }
            }

            return false;
        }

        private bool RequiresNonNullFlow(IdentifierNameSyntax id)
        {
            ExpressionSyntax expr = id;
            while (expr.Parent is ParenthesizedExpressionSyntax paren)
                expr = paren;

            var parent = expr.Parent;
            if (parent is PostfixUnaryExpressionSyntax post &&
                post.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            {
                return false;
            }

            if (IsWriteOnlySimpleAssignmentTarget(expr))
                return false;

            if (_model.GetTypeInfo(expr).Nullability.FlowState != NullableFlowState.NotNull)
                return false;

            if (IsDereferenced(expr, parent))
                return true;

            if (parent is BinaryExpressionSyntax or IsPatternExpressionSyntax or ConditionalAccessExpressionSyntax)
                return false;

            if (parent is ArgumentSyntax arg && arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword))
                return false;

            var converted = _model.GetTypeInfo(expr).ConvertedType;
            return converted is { IsValueType: false, NullableAnnotation: NullableAnnotation.NotAnnotated };
        }

        private static bool IsWriteOnlySimpleAssignmentTarget(ExpressionSyntax expr)
        {
            SyntaxNode current = expr;
            while (current.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax tuple })
                current = tuple;

            return current.Parent is AssignmentExpressionSyntax assign &&
                   assign.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                   assign.Left == current;
        }

        private static bool IsDereferenced(ExpressionSyntax expr, SyntaxNode? parent) => parent switch
        {
            MemberAccessExpressionSyntax ma => ma.Expression == expr,
            ElementAccessExpressionSyntax ea => ea.Expression == expr,
            InvocationExpressionSyntax inv => inv.Expression == expr,
            AwaitExpressionSyntax aw => aw.Expression == expr,
            ForEachStatementSyntax fe => fe.Expression == expr,
            ThrowStatementSyntax ts => ts.Expression == expr,
            ThrowExpressionSyntax te => te.Expression == expr,
            LockStatementSyntax ls => ls.Expression == expr,
            _ => false
        };

        private bool HasIntraStatementNullGuard(IdentifierNameSyntax id, ISymbol symbol, StatementSyntax topLevelStmt)
        {
            SyntaxNode? current = id;
            while (current != null)
            {
                var parent = current.Parent;
                if (parent == null)
                    break;

                var guarded = parent switch
                {
                    BinaryExpressionSyntax bin when
                        (bin.IsKind(SyntaxKind.LogicalAndExpression) ||
                         bin.IsKind(SyntaxKind.LogicalOrExpression) ||
                         bin.IsKind(SyntaxKind.CoalesceExpression)) &&
                        current == bin.Right => MentionsSymbol(bin.Left, symbol),
                    ConditionalExpressionSyntax cond when
                        current == cond.WhenTrue || current == cond.WhenFalse => MentionsSymbol(cond.Condition, symbol),
                    IfStatementSyntax ifStmt when
                        current == ifStmt.Statement || current == ifStmt.Else => MentionsSymbol(ifStmt.Condition, symbol),
                    WhileStatementSyntax whileStmt when
                        current == whileStmt.Statement => MentionsSymbol(whileStmt.Condition, symbol),
                    SwitchExpressionArmSyntax arm when
                        current == arm.Expression && arm.Parent is SwitchExpressionSyntax swExpr =>
                            MentionsSymbol(swExpr.GoverningExpression, symbol),
                    SwitchSectionSyntax section when
                        section.Parent is SwitchStatementSyntax swStmt =>
                            MentionsSymbol(swStmt.Expression, symbol),
                    _ => false
                };

                if (guarded)
                    return true;

                if (parent == topLevelStmt)
                    break;

                current = parent;
            }

            return false;
        }

        private bool MentionsSymbol(SyntaxNode node, ISymbol symbol)
        {
            foreach (var id in node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                if (SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(id).Symbol, symbol))
                    return true;
            }

            return false;
        }

        private static bool IsHoistableType(ITypeSymbol? type)
        {
            if (type == null || type.TypeKind == TypeKind.Error || type.IsRefLikeType || type.IsAnonymousType)
                return false;

            switch (type)
            {
                case IArrayTypeSymbol array:
                    return IsHoistableType(array.ElementType);
                case IPointerTypeSymbol pointer:
                    return IsHoistableType(pointer.PointedAtType);
                case IFunctionPointerTypeSymbol fnPtr:
                    if (!IsHoistableType(fnPtr.Signature.ReturnType))
                        return false;
                    foreach (var p in fnPtr.Signature.Parameters)
                    {
                        if (!IsHoistableType(p.Type))
                            return false;
                    }
                    return true;
                case INamedTypeSymbol named:
                    if (named.IsFileLocal)
                        return false;
                    if (!named.CanBeReferencedByName && !named.IsTupleType)
                        return false;
                    if (named.ContainingType != null && !IsHoistableType(named.ContainingType))
                        return false;
                    foreach (var arg in named.TypeArguments)
                    {
                        if (!IsHoistableType(arg))
                            return false;
                    }
                    return true;
                default:
                    return true;
            }
        }

        private static StatementSyntax CreateAssignmentStatement(string identifierText, ExpressionSyntax initializerValue)
        {
            var shell = (ExpressionStatementSyntax)SyntaxFactory.ParseStatement($"{identifierText} = __obfyInitExpr;");
            var rightMarker = ((AssignmentExpressionSyntax)shell.Expression).Right;
            var cleanValue = initializerValue
                .WithLeadingTrivia(SyntaxTriviaList.Empty)
                .WithTrailingTrivia(SyntaxTriviaList.Empty);
            return shell.ReplaceNode(rightMarker, cleanValue);
        }

        private BlockSyntax ConvertToSwitchDispatcher(MethodDeclarationSyntax method, bool needsReturnValue, HashSet<string> usedNames)
        {
            var body = method.Body!;
            if (body.Statements.Count < 3)
                return body;

            // An out parameter must be definitely assigned before the method returns. Once each
            // statement sits in its own switch section the compiler can no longer prove that (CS0177).
            if (method.ParameterList.Parameters.Any(p => p.Modifiers.Any(SyntaxKind.OutKeyword)))
                return body;

            if (!CanFlattenAndPlan(method, body, out var hoistedLocals, out var caseEntries))
                return body;

            // Create state variable and switch-based dispatcher
            string stateVar;
            do
            {
                stateVar = $"__state_{_random.Next(1000, 9999)}";
            } while (!usedNames.Add(stateVar));

            // Assign random, distinct state numbers. The range grows with the statement count so a long
            // method (a large InitializeComponent) can never run out of unused states and spin forever;
            // it stays far above the count, so the draw below finishes after a few retries at most.
            var stateRange = Math.Max(900, caseEntries.Count * 4);
            var states = new int[caseEntries.Count];
            var usedStates = new HashSet<int>();
            for (var i = 0; i < caseEntries.Count; i++)
            {
                int state;
                do
                {
                    state = _random.Next(100, 100 + stateRange);
                } while (!usedStates.Add(state));
                states[i] = state;
            }

            // Fisher-Yates shuffle the case section order so cases do not appear in sequential order.
            var order = new int[caseEntries.Count];
            for (var i = 0; i < order.Length; i++)
                order[i] = i;
            for (var i = order.Length - 1; i > 0; i--)
            {
                var j = _random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            if (order.Length >= 2 && IsIdentityOrder(order))
                (order[0], order[1]) = (order[1], order[0]);

            // The dispatcher is parsed from text with a placeholder statement per original statement, so
            // it carries real whitespace; each placeholder is then swapped for the original/rewritten statement.
            var text = new System.Text.StringBuilder();
            text.AppendLine("{");
            foreach (var hoisted in hoistedLocals)
            {
                var defaultExpr = hoisted.UseNullForgiving
                    ? $"default({hoisted.TypeText})!"
                    : $"default({hoisted.TypeText})";
                text.AppendLine($"    {hoisted.TypeText} {hoisted.IdentifierText} = {defaultExpr};");
            }
            text.AppendLine($"    int {stateVar} = {states[0].ToString(CultureInfo.InvariantCulture)};");
            text.AppendLine($"    while ({stateVar} >= 0)");
            text.AppendLine("    {");
            text.AppendLine($"        switch ({stateVar})");
            text.AppendLine("        {");
            foreach (var i in order)
            {
                var nextState = i + 1 < caseEntries.Count ? states[i + 1] : -1;
                var delta = unchecked(states[i] ^ nextState);
                text.AppendLine($"            case {states[i].ToString(CultureInfo.InvariantCulture)}:");
                text.AppendLine($"                {StatementMarkerPrefix}{i.ToString(CultureInfo.InvariantCulture)};");
                if (!IsTerminalStatement(caseEntries[i].Original))
                {
                    text.AppendLine($"                {stateVar} ^= {delta.ToString(CultureInfo.InvariantCulture)};");
                    text.AppendLine("                break;");
                }
            }

            text.AppendLine("            default:");
            text.AppendLine("                break;");
            text.AppendLine("        }");
            text.AppendLine("    }");

            // For a value-returning method the original return lives inside a switch case, so the
            // compiler cannot see that the loop always returns and reports CS0161. CanFlatten forbids
            // early return; a final throw (or other allowed statement) may still flatten. The original
            // body already returns or throws, so this terminal is unreachable and only satisfies
            // definite-assignment.
            if (needsReturnValue)
                text.AppendLine("    throw new global::System.InvalidOperationException();");

            text.AppendLine("}");

            var shell = (BlockSyntax)SyntaxFactory.ParseStatement(text.ToString());
            var markers = shell.DescendantNodes().OfType<ExpressionStatementSyntax>()
                .Where(e => e.Expression is IdentifierNameSyntax id &&
                            id.Identifier.ValueText.StartsWith(StatementMarkerPrefix, StringComparison.Ordinal))
                .ToList();

            var dispatcher = shell.ReplaceNodes(markers, (original, _) =>
            {
                var name = ((IdentifierNameSyntax)original.Expression).Identifier.ValueText;
                return caseEntries[int.Parse(name[StatementMarkerPrefix.Length..], CultureInfo.InvariantCulture)].InCase;
            });

            // Keep the layout around the original braces (and any comment before the closing one).
            return dispatcher
                .WithOpenBraceToken(dispatcher.OpenBraceToken.WithTriviaFrom(body.OpenBraceToken))
                .WithCloseBraceToken(dispatcher.CloseBraceToken.WithTriviaFrom(body.CloseBraceToken));
        }

        private static bool IsIdentityOrder(int[] order)
        {
            for (var i = 0; i < order.Length; i++)
            {
                if (order[i] != i)
                    return false;
            }
            return true;
        }

        private bool IsTerminalStatement(StatementSyntax statement)
        {
            if (statement is ReturnStatementSyntax or ThrowStatementSyntax)
                return true;

            var flow = _model.AnalyzeControlFlow(statement);
            return flow is { Succeeded: true, EndPointIsReachable: false };
        }

        private const string StatementMarkerPrefix = "__obfyStatement";
    }
}
