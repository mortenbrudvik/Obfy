using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Obfy.Core.Obfuscators.Source;

/// <summary>
/// Shared helper utilities for Roslyn source obfuscators: non-colliding helper naming,
/// single-file/multi-file helper emission with balanced preprocessor directives,
/// expression-tree guards, and CSPRNG masked key reconstruction.
/// </summary>
internal static class SourceRuntimeHelper
{
    public const string RuntimeTypePrefix = "__Obfy";

    private static readonly byte[] HashSeparator = [0];

    /// <summary>
    /// Returns the first assembly-unique helper type name starting with <paramref name="baseName"/>
    /// and an 8-hex-char assembly fingerprint that neither collides with any declared type or file
    /// stem in <paramref name="compilation"/> nor any metadata type in <c>Obfy.Runtime</c> across
    /// <paramref name="compilation"/> and its referenced assemblies.
    /// </summary>
    public static string ChooseHelperName(Compilation compilation, string baseName)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentException.ThrowIfNullOrEmpty(baseName);

        var takenTypes = new HashSet<string>(StringComparer.Ordinal);
        var takenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tree in compilation.SyntaxTrees)
        {
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (declaration.Identifier.ValueText.StartsWith(baseName, StringComparison.Ordinal))
                    takenTypes.Add(declaration.Identifier.ValueText);
            }

            if (!string.IsNullOrEmpty(tree.FilePath))
                takenFiles.Add(Path.GetFileNameWithoutExtension(tree.FilePath));
        }

        var rootedBase = $"{baseName}_{ComputeAssemblySuffix(compilation)}";
        var candidate = rootedBase;
        for (var n = 1;
             takenTypes.Contains(candidate) ||
             takenFiles.Contains(candidate) ||
             compilation.GetTypesByMetadataName($"Obfy.Runtime.{candidate}").Length > 0;
             n++)
        {
            candidate = $"{rootedBase}_{n}";
        }

        return candidate;
    }

    private static string ComputeAssemblySuffix(Compilation compilation)
    {
        byte[] hash;
        if (!string.IsNullOrEmpty(compilation.AssemblyName))
        {
            hash = SHA256.HashData(Encoding.UTF8.GetBytes(compilation.AssemblyName));
        }
        else
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var tree in compilation.SyntaxTrees
                         .OrderBy(static t => t.FilePath ?? string.Empty, StringComparer.Ordinal)
                         .ThenBy(static t => t.ToString(), StringComparer.Ordinal))
            {
                hasher.AppendData(Encoding.UTF8.GetBytes(tree.FilePath ?? string.Empty));
                hasher.AppendData(HashSeparator);
                hasher.AppendData(Encoding.UTF8.GetBytes(tree.ToString()));
                hasher.AppendData(HashSeparator);
            }

            hash = hasher.GetHashAndReset();
        }

        return Convert.ToHexStringLower(hash.AsSpan(0, 4));
    }

    /// <summary>
    /// Returns true when <paramref name="node"/> sits inside an injected Obfy runtime helper type
    /// (<c>__Obfy*</c> or <c>namespace Obfy.Runtime</c>).
    /// </summary>
    public static bool IsInsideObfyHelper(SyntaxNode node)
    {
        foreach (var type in node.Ancestors().OfType<TypeDeclarationSyntax>())
        {
            if (type.Identifier.ValueText.StartsWith(RuntimeTypePrefix, StringComparison.Ordinal))
                return true;
        }

        foreach (var ns in node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
        {
            if (ns.Name.ToString() == "Obfy.Runtime")
                return true;
        }

        return false;
    }

    /// <summary>
    /// Attaches a self-contained runtime helper compilation unit to <paramref name="trees"/>.
    /// Single-file inputs stay one output file; multi-file compilations receive a dedicated
    /// <c>{helperName}.cs</c> tree.
    /// </summary>
    public static void AttachHelper(
        List<SyntaxTree> trees,
        CSharpCompilation originalCompilation,
        string helperName,
        string helperSource)
    {
        var helperOptions = originalCompilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions;
        var helperRoot = SyntaxFactory.ParseCompilationUnit(helperSource, options: helperOptions);
        if (trees.Count == 1)
        {
            trees[0] = AppendToTree(trees[0], helperRoot.Members[0]);
        }
        else
        {
            trees.Add(CSharpSyntaxTree.Create(helperRoot, options: helperOptions, path: helperName + ".cs"));
        }
    }

    /// <summary>
    /// Emits a C# 7.3 <c>private static byte[] InitKey()</c> method that reconstructs
    /// <paramref name="key"/> in a Fisher-Yates shuffled order using per-build CSPRNG parameters
    /// so no plaintext key literal exists in source.
    /// </summary>
    public static string GenerateMaskedKeyMethod(byte[] key, string indent = "        ")
    {
        ArgumentNullException.ThrowIfNull(key);

        var paramsBytes = RandomNumberGenerator.GetBytes(3);
        var mask = paramsBytes[0];
        var addend = paramsBytes[1];
        var stride = (byte)(paramsBytes[2] | 1);

        var order = new int[key.Length];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;
        for (var i = order.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        var sb = new StringBuilder();
        sb.Append(indent).AppendLine("private static byte[] InitKey()");
        sb.Append(indent).AppendLine("{");
        sb.Append(indent).Append("    byte[] k = new byte[").Append(key.Length.ToString(CultureInfo.InvariantCulture)).AppendLine("];");

        foreach (var idx in order)
        {
            var offset = (byte)unchecked(idx * stride + addend);
            var encoded = (byte)(unchecked((byte)(key[idx] + offset)) ^ mask);
            sb.Append(indent)
              .AppendFormat(
                  CultureInfo.InvariantCulture,
                  "    k[{0}] = unchecked((byte)((0x{1:X2} ^ 0x{2:X2}) - ({0} * 0x{3:X2} + 0x{4:X2})));",
                  idx, encoded, mask, stride, addend)
              .AppendLine();
        }

        sb.Append(indent).AppendLine("    return k;");
        sb.Append(indent).Append('}');
        return sb.ToString();
    }

    public static int GenerateNonZeroInt32()
    {
        int value;
        do
        {
            value = BinaryPrimitives.ReadInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        }
        while (value == 0);
        return value;
    }

    /// <summary>
    /// Appends a namespace to the end of a file. A file-scoped namespace cannot share a file with a
    /// second namespace, so it becomes the equivalent block-scoped one first.
    /// </summary>
    public static SyntaxTree AppendToTree(SyntaxTree tree, MemberDeclarationSyntax member)
    {
        var root = (CompilationUnitSyntax)tree.GetRoot();
        var newLine = SyntaxFactory.EndOfLine("\n");
        var members = root.Members;
        var eof = root.EndOfFileToken;

        if (members.OfType<FileScopedNamespaceDeclarationSyntax>().FirstOrDefault() is { } scoped)
        {
            var (leadingCloseTrivia, trailingCloseTrivia, remainingEofTrivia) =
                SplitFileScopedEofTrivia(root, scoped, eof.LeadingTrivia, newLine);

            var block = SyntaxFactory.NamespaceDeclaration(
                scoped.AttributeLists,
                scoped.Modifiers,
                scoped.NamespaceKeyword,
                scoped.Name,
                SyntaxFactory.Token(SyntaxKind.OpenBraceToken)
                    .WithLeadingTrivia(newLine)
                    .WithTrailingTrivia(scoped.SemicolonToken.TrailingTrivia),
                scoped.Externs,
                scoped.Usings,
                scoped.Members,
                SyntaxFactory.Token(SyntaxKind.CloseBraceToken)
                    .WithLeadingTrivia(leadingCloseTrivia)
                    .WithTrailingTrivia(trailingCloseTrivia),
                default);
            members = members.Replace(scoped, block);
            eof = eof.WithLeadingTrivia(remainingEofTrivia);
        }

        var newRoot = root
            .WithMembers(members.Add(member.WithLeadingTrivia(newLine, newLine)))
            .WithEndOfFileToken(eof);
        return CSharpSyntaxTree.Create(
            newRoot,
            options: tree.Options as CSharpParseOptions,
            path: tree.FilePath,
            encoding: tree.Encoding);
    }

    private static (SyntaxTriviaList LeadingClose, SyntaxTriviaList TrailingClose, SyntaxTriviaList RemainingEof)
        SplitFileScopedEofTrivia(
            CompilationUnitSyntax root,
            FileScopedNamespaceDeclarationSyntax scoped,
            SyntaxTriviaList eofTrivia,
            SyntaxTrivia newLine)
    {
        var outerDepth = 0;
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            if (trivia.SpanStart >= scoped.SemicolonToken.SpanStart)
                break;
            UpdateDirectiveDepth(trivia, ref outerDepth);
        }

        var innerDepth = 0;
        foreach (var trivia in scoped.DescendantTrivia(descendIntoTrivia: true))
        {
            if (trivia.SpanStart < scoped.SemicolonToken.Span.End)
                continue;
            UpdateDirectiveDepth(trivia, ref innerDepth, ref outerDepth);
        }

        if (innerDepth == 0 && !eofTrivia.Any(static t => t.IsDirective))
        {
            return (SyntaxFactory.TriviaList(newLine), SyntaxFactory.TriviaList(newLine), eofTrivia);
        }

        var beforeClose = new List<SyntaxTrivia>();
        var afterClose = new List<SyntaxTrivia>();
        var index = 0;

        // Directives opened inside the file-scoped namespace (e.g. `#if ...` before a type) must close
        // inside the converted block namespace before its closing `}`.
        while (index < eofTrivia.Count && innerDepth > 0)
        {
            var trivia = eofTrivia[index++];
            beforeClose.Add(trivia);
            UpdateDirectiveDepth(trivia, ref innerDepth);
        }

        // Remaining directives close an `#if` opened before the namespace (go after `}` so the appended
        // helper stays outside the conditional) or belong to a trailing block after the last member.
        var lastRemainingDirective = -1;
        for (var i = index; i < eofTrivia.Count; i++)
        {
            if (eofTrivia[i].IsDirective)
                lastRemainingDirective = i;
        }

        if (lastRemainingDirective >= index)
        {
            if (outerDepth > 0)
            {
                var localDepth = 0;
                while (index <= lastRemainingDirective && (outerDepth > 0 || localDepth > 0))
                {
                    var trivia = eofTrivia[index++];
                    afterClose.Add(trivia);
                    UpdateDirectiveDepth(trivia, ref localDepth, ref outerDepth);
                }
            }
            else
            {
                while (index <= lastRemainingDirective)
                    beforeClose.Add(eofTrivia[index++]);
            }
        }

        var remaining = new List<SyntaxTrivia>(eofTrivia.Count - index);
        for (var i = index; i < eofTrivia.Count; i++)
            remaining.Add(eofTrivia[i]);

        if (beforeClose.Count == 0 || !EndsWithNewLine(beforeClose[^1]))
            beforeClose.Add(newLine);

        if (afterClose.Count > 0)
        {
            if (!afterClose[0].IsKind(SyntaxKind.EndOfLineTrivia))
                afterClose.Insert(0, newLine);
            if (!EndsWithNewLine(afterClose[^1]))
                afterClose.Add(newLine);
        }
        else
        {
            afterClose.Add(newLine);
        }

        return (SyntaxFactory.TriviaList(beforeClose), SyntaxFactory.TriviaList(afterClose), SyntaxFactory.TriviaList(remaining));
    }

    private static bool IsDirectiveOpen(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.IfDirectiveTrivia) || trivia.IsKind(SyntaxKind.RegionDirectiveTrivia);

    private static bool IsDirectiveClose(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia) || trivia.IsKind(SyntaxKind.EndRegionDirectiveTrivia);

    private static void UpdateDirectiveDepth(SyntaxTrivia trivia, ref int depth)
    {
        if (IsDirectiveOpen(trivia))
            depth++;
        else if (IsDirectiveClose(trivia) && depth > 0)
            depth--;
    }

    private static void UpdateDirectiveDepth(SyntaxTrivia trivia, ref int innerDepth, ref int outerDepth)
    {
        if (IsDirectiveOpen(trivia))
        {
            innerDepth++;
        }
        else if (IsDirectiveClose(trivia))
        {
            if (innerDepth > 0)
                innerDepth--;
            else if (outerDepth > 0)
                outerDepth--;
        }
    }

    private static bool EndsWithNewLine(SyntaxTrivia trivia)
    {
        if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            return true;
        var text = trivia.ToFullString();
        return text.EndsWith('\n') || text.EndsWith('\r');
    }

    /// <summary>
    /// Returns true when <paramref name="node"/> sits inside an <c>Expression&lt;...&gt;</c>
    /// lambda or an <c>IQueryable</c> query clause whose expressions compile to expression trees.
    /// </summary>
    public static bool IsInsideExpressionTree(SyntaxNode node, SemanticModel model)
    {
        SyntaxNode? child = node;
        for (var current = node.Parent; current != null; child = current, current = current.Parent)
        {
            if (current is AnonymousFunctionExpressionSyntax lambda)
            {
                var converted = model.GetTypeInfo(lambda).ConvertedType;
                if (IsExpressionType(converted))
                    return true;
            }
            else if (current is QueryClauseSyntax clause)
            {
                var isInitialFromSource =
                    clause is FromClauseSyntax fromClause &&
                    child == fromClause.Expression &&
                    fromClause.Parent is QueryExpressionSyntax;
                var isJoinInSource =
                    clause is JoinClauseSyntax joinClause &&
                    child == joinClause.InExpression;

                if (!isInitialFromSource && !isJoinInSource && IsQueryableQueryClause(clause, model))
                    return true;
            }
            else if (current is SelectOrGroupClauseSyntax or OrderingSyntax)
            {
                if (model.GetSymbolInfo(current).Symbol is IMethodSymbol method &&
                    TakesExpressionParameter(method))
                {
                    return true;
                }
            }
            else if (current is QueryBodySyntax body &&
                     FindEnclosingQueryExpression(body) is { } query &&
                     IsQueryableExpression(query.FromClause.Expression, model))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsQueryableQueryClause(QueryClauseSyntax clause, SemanticModel model)
    {
        var info = model.GetQueryClauseInfo(clause);
        return (info.OperationInfo.Symbol is IMethodSymbol op && TakesExpressionParameter(op)) ||
               (info.CastInfo.Symbol is IMethodSymbol cast && TakesExpressionParameter(cast));
    }

    private static bool IsQueryableExpression(ExpressionSyntax expr, SemanticModel model)
    {
        var typeInfo = model.GetTypeInfo(expr);
        return IsQueryableType(typeInfo.Type) || IsQueryableType(typeInfo.ConvertedType);
    }

    private static QueryExpressionSyntax? FindEnclosingQueryExpression(QueryBodySyntax body)
    {
        SyntaxNode? current = body.Parent;
        while (current != null)
        {
            switch (current)
            {
                case QueryExpressionSyntax query:
                    return query;
                case QueryContinuationSyntax or QueryBodySyntax:
                    current = current.Parent;
                    break;
                default:
                    return null;
            }
        }

        return null;
    }

    private static bool TakesExpressionParameter(IMethodSymbol method) =>
        method.Parameters.Any(p => IsExpressionType(p.Type));

    private static bool IsQueryableType(ITypeSymbol? type)
    {
        if (type == null)
            return false;
        if (IsSystemLinqIQueryable(type))
            return true;
        return type.AllInterfaces.Any(IsSystemLinqIQueryable);

        static bool IsSystemLinqIQueryable(ITypeSymbol t) =>
            t is INamedTypeSymbol { Name: "IQueryable" } named &&
            named.ContainingNamespace?.ToDisplayString() == "System.Linq";
    }

    private static bool IsExpressionType(ITypeSymbol? type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (current is INamedTypeSymbol named &&
                named.Name is "Expression" or "LambdaExpression" &&
                named.ContainingNamespace?.ToDisplayString() == "System.Linq.Expressions")
            {
                return true;
            }
        }

        return false;
    }
}
