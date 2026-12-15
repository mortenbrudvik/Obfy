using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;

namespace Obfy.Core.Obfuscators.Source;

/// <summary>
/// Strips XML documentation comments, code comments, and region directives from C# source code
/// while preserving conditional compilation and compiler directives.
/// </summary>
public class SourceMetadataRemoval : IObfuscator
{
    private readonly ILogger<SourceMetadataRemoval> _logger;

    public SourceMetadataRemoval(ILogger<SourceMetadataRemoval> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "SourceMetadataRemoval";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.MetadataRemoval;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.SourceCode;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) =>
        settings.Metadata.StripDocumentation || settings.Metadata.RemoveDebugInfo;

    /// <inheritdoc/>
    public async Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var compilation = context.RequireCompilation();
        var settings = context.Settings.Metadata;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting source metadata removal");

        try
        {
            var newTrees = new List<SyntaxTree>();

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                var rewriter = new MetadataRemovalRewriter(settings);
                var newRoot = rewriter.Visit(root);

                stats.MetadataItemsRemoved += rewriter.RemovedCount;

                newTrees.Add(rewriter.RemovedCount > 0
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

            if (stats.MetadataItemsRemoved > 0)
            {
                SourceOutputCheck.WarnOnNewErrors(
                    "Source metadata removal", compilation, newCompilation, context.Warnings, cancellationToken);
            }

            _logger.LogInformation("Removed {Count} metadata trivia items from source code", stats.MetadataItemsRemoved);

            return ObfuscationResult.Successful(stats);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Source metadata removal failed ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Source metadata removal failed: {ex.Message}", ex);
        }
    }

    private sealed class MetadataRemovalRewriter : CSharpSyntaxRewriter
    {
        private readonly MetadataSettings _settings;

        public int RemovedCount { get; private set; }

        public MetadataRemovalRewriter(MetadataSettings settings)
            : base(visitIntoStructuredTrivia: false)
        {
            _settings = settings;
        }

        public override SyntaxToken VisitToken(SyntaxToken token)
        {
            var (newLeading, removedLeading) = StripTriviaList(token.LeadingTrivia, isLeading: true);
            var (newTrailing, removedTrailing) = StripTriviaList(token.TrailingTrivia, isLeading: false);

            RemovedCount += removedLeading + removedTrailing;

            // Ensure stripping an inline /* ... */ or /** ... */ comment between adjacent tokens
            // (e.g. `int/*c*/x` or `a+/*c*/+b`) never fuses two tokens together.
            if (token.Span.Length > 0 && !HasSeparator(newTrailing))
            {
                var nextToken = token.GetNextToken(includeZeroWidth: false);
                if (nextToken.Span.Length > 0)
                {
                    var (nextLeading, nextRemoved) = StripTriviaList(nextToken.LeadingTrivia, isLeading: true);
                    if ((removedTrailing > 0 || nextRemoved > 0) && !HasSeparator(nextLeading))
                    {
                        newTrailing = newTrailing.Add(SyntaxFactory.Space);
                    }
                }
            }

            if (removedLeading == 0 && removedTrailing == 0 && newTrailing.Count == token.TrailingTrivia.Count)
                return token;

            return token
                .WithLeadingTrivia(newLeading)
                .WithTrailingTrivia(newTrailing);
        }

        private (SyntaxTriviaList Trivia, int Removed) StripTriviaList(SyntaxTriviaList list, bool isLeading)
        {
            if (list.Count == 0)
                return (list, 0);

            var kept = new List<SyntaxTrivia>(list.Count);
            var removed = 0;

            for (var i = 0; i < list.Count; i++)
            {
                var trivia = list[i];
                if (!ShouldStrip(trivia))
                {
                    kept.Add(trivia);
                    continue;
                }

                removed++;

                if (trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                    trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                {
                    if (TryExtractEndOfLine(trivia.ToFullString(), out var eol))
                    {
                        if (isLeading &&
                            IsAtLineStart(kept) &&
                            i + 1 < list.Count &&
                            list[i + 1].IsKind(SyntaxKind.EndOfLineTrivia))
                        {
                            DropTrailingLineWhitespace(kept);
                        }
                        else
                        {
                            kept.Add(eol);
                        }
                    }

                    continue;
                }

                if (!isLeading)
                    continue;

                // Line-ending trivia (`/// ...` and `#region`/`#endregion`) already owns its trailing newline.
                // Single-line `//` comments on their own line sit before an EndOfLineTrivia that would become a blank line.
                var isStandaloneLineStart = IsAtLineStart(kept);
                if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia))
                {
                    if (isStandaloneLineStart && i + 1 < list.Count && list[i + 1].IsKind(SyntaxKind.EndOfLineTrivia))
                    {
                        DropTrailingLineWhitespace(kept);
                        i++;
                    }
                }
                else if (trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                         trivia.IsKind(SyntaxKind.RegionDirectiveTrivia) ||
                         trivia.IsKind(SyntaxKind.EndRegionDirectiveTrivia))
                {
                    if (isStandaloneLineStart)
                        DropTrailingLineWhitespace(kept);
                }
            }

            return removed == 0
                ? (list, 0)
                : (SyntaxFactory.TriviaList(kept), removed);
        }

        private bool ShouldStrip(SyntaxTrivia trivia)
        {
            if (_settings.StripDocumentation &&
                (trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                 trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)))
            {
                return true;
            }

            if (_settings.RemoveDebugInfo &&
                (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) ||
                 trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                 trivia.IsKind(SyntaxKind.RegionDirectiveTrivia) ||
                 trivia.IsKind(SyntaxKind.EndRegionDirectiveTrivia)))
            {
                return true;
            }

            return false;
        }

        private static bool TryExtractEndOfLine(string text, out SyntaxTrivia endOfLine)
        {
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\r')
                {
                    endOfLine = i + 1 < text.Length && text[i + 1] == '\n'
                        ? SyntaxFactory.CarriageReturnLineFeed
                        : SyntaxFactory.EndOfLine("\r");
                    return true;
                }

                if (text[i] == '\n')
                {
                    endOfLine = SyntaxFactory.LineFeed;
                    return true;
                }
            }

            endOfLine = default;
            return false;
        }

        private static bool IsAtLineStart(List<SyntaxTrivia> kept)
        {
            for (var i = kept.Count - 1; i >= 0; i--)
            {
                var t = kept[i];
                if (t.IsKind(SyntaxKind.EndOfLineTrivia) || t.IsDirective)
                    return true;
                if (!t.IsKind(SyntaxKind.WhitespaceTrivia))
                    return false;
            }

            return true;
        }

        private static void DropTrailingLineWhitespace(List<SyntaxTrivia> kept)
        {
            while (kept.Count > 0 && kept[^1].IsKind(SyntaxKind.WhitespaceTrivia))
                kept.RemoveAt(kept.Count - 1);
        }

        private static bool HasSeparator(SyntaxTriviaList list)
        {
            foreach (var trivia in list)
            {
                if (trivia.IsKind(SyntaxKind.WhitespaceTrivia) ||
                    trivia.IsKind(SyntaxKind.EndOfLineTrivia) ||
                    trivia.IsDirective)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
