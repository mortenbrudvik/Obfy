using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Source;

/// <summary>
/// Injects managed and (profile-gated) native anti-debugging checks into C# source code using Roslyn.
/// </summary>
public class SourceAntiDebug : IObfuscator
{
    private const string HelperBaseName = "__ObfyAntiDebug";

    private readonly ILogger<SourceAntiDebug> _logger;

    public SourceAntiDebug(ILogger<SourceAntiDebug> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "SourceAntiDebug";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.AntiDebug;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.SourceCode;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.Protection.AntiDebug;

    /// <inheritdoc/>
    public async Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var compilation = context.RequireCompilation();
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting source anti-debug protection injection");

        try
        {
            var emitKernel32Checks = RuntimeProfileGating.AllowsKernel32PInvoke(context.Settings.RuntimeProfile);
            if (!emitKernel32Checks)
            {
                var warning =
                    $"Anti-debug: kernel32 P/Invoke checks omitted for {RuntimeProfileGating.Describe(context.Settings.RuntimeProfile)}; " +
                    "managed Debugger and TickCount checks still run.";
                context.Warnings.Add(warning);
                _logger.LogWarning("{Warning}", warning);
            }

            var newTrees = new List<SyntaxTree>();
            var helperName = SourceRuntimeHelper.ChooseHelperName(compilation, HelperBaseName);
            var scope = new SourceScope(context.Settings, context.Warnings);
            scope.WarnIfInclusionsMatchedNothing(compilation, context.Warnings);

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                var model = compilation.GetSemanticModel(tree);
                var rewriter = new AntiDebugRewriter(model, helperName, scope);
                var newRoot = rewriter.Visit(root);

                stats.ProtectionsApplied += rewriter.MethodsInstrumented;

                newTrees.Add(rewriter.MethodsInstrumented > 0
                    ? CSharpSyntaxTree.Create(
                        (CSharpSyntaxNode)newRoot,
                        options: tree.Options as CSharpParseOptions,
                        path: tree.FilePath,
                        encoding: tree.Encoding)
                    : tree);
            }

            if (stats.ProtectionsApplied > 0)
            {
                var helperClass = GenerateAntiDebugHelper(helperName, emitKernel32Checks);
                SourceRuntimeHelper.AttachHelper(newTrees, compilation, helperName, helperClass);
            }

            var newCompilation = compilation
                .RemoveAllSyntaxTrees()
                .AddSyntaxTrees(newTrees);
            context.Compilation = newCompilation;

            if (stats.ProtectionsApplied > 0)
            {
                SourceOutputCheck.WarnOnNewErrors(
                    "Source anti-debug", compilation, newCompilation, context.Warnings, cancellationToken);
            }

            _logger.LogInformation("Applied source anti-debug check to {Count} methods", stats.ProtectionsApplied);

            return ObfuscationResult.Successful(stats);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Source anti-debug injection failed ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Source anti-debug injection failed: {ex.Message}", ex);
        }
    }

    private static string GenerateAntiDebugHelper(string helperName, bool emitKernel32Checks)
    {
        var nativeField = emitKernel32Checks
            ? "\n        private static volatile int _nativeProbe;"
            : string.Empty;

        var nativeChecks = emitKernel32Checks
            ? """

                        if (_nativeProbe >= 0 &&
                            global::System.Environment.OSVersion.Platform == global::System.PlatformID.Win32NT)
                        {
                            try
                            {
                                if (IsDebuggerPresent())
                                {
                                    Fail();
                                }

                                bool remote = false;
                                if (CheckRemoteDebuggerPresent(GetCurrentProcess(), out remote) && remote)
                                {
                                    Fail();
                                }
                            }
                            catch (global::System.DllNotFoundException)
                            {
                                _nativeProbe = -1;
                            }
                            catch (global::System.EntryPointNotFoundException)
                            {
                                _nativeProbe = -1;
                            }
                        }
            """
            : string.Empty;

        var nativeImports = emitKernel32Checks
            ? """

                    [global::System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
                    [return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)]
                    private static extern bool IsDebuggerPresent();

                    [global::System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
                    [return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)]
                    private static extern bool CheckRemoteDebuggerPresent(
                        global::System.IntPtr hProcess,
                        [global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)] out bool isDebuggerPresent);

                    [global::System.Runtime.InteropServices.DllImport("kernel32.dll")]
                    private static extern global::System.IntPtr GetCurrentProcess();
            """
            : string.Empty;

        return $$"""
            namespace Obfy.Runtime
            {
                internal static class {{helperName}}
                {
                    private static readonly object _sync = new object();
                    private static volatile int _lastDeepCheck;
                    private static volatile int _deepChecked;{{nativeField}}

                    internal static void Check()
                    {
                        if (global::System.Diagnostics.Debugger.IsAttached)
                        {
                            Fail();
                        }

                        int now = global::System.Environment.TickCount;
                        if (_deepChecked != 0 && unchecked((uint)(now - _lastDeepCheck)) < 500u)
                        {
                            return;
                        }

                        lock (_sync)
                        {
                            now = global::System.Environment.TickCount;
                            if (_deepChecked != 0 && unchecked((uint)(now - _lastDeepCheck)) < 500u)
                            {
                                return;
                            }
                            _lastDeepCheck = now;
                            _deepChecked = 1;
                        }

                        if (global::System.Diagnostics.Debugger.IsLogging())
                        {
                            Fail();
                        }{{nativeChecks}}
                    }

                    private static void Fail()
                    {
                        global::System.Environment.FailFast(string.Empty);
                    }{{nativeImports}}
                }
            }
            """;
    }

    private sealed class AntiDebugRewriter : CSharpSyntaxRewriter
    {
        private readonly SemanticModel _model;
        private readonly string _helperName;
        private readonly SourceScope _scope;

        public int MethodsInstrumented { get; private set; }

        public AntiDebugRewriter(SemanticModel model, string helperName, SourceScope scope)
        {
            _model = model;
            _helperName = helperName;
            _scope = scope;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (node.Body == null)
                return base.VisitMethodDeclaration(node);

            if (SourceRuntimeHelper.IsInsideObfyHelper(node))
                return base.VisitMethodDeclaration(node);

            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol != null && _scope.IsExcludedByAttribute(symbol, ObfuscationFeature.All))
                return base.VisitMethodDeclaration(node);

            if (!_scope.Allows(symbol))
                return base.VisitMethodDeclaration(node);

            if (AlreadyInstrumented(node.Body))
                return base.VisitMethodDeclaration(node);

            var checkStatement = CreateCheckStatement(node, node.Body, _helperName);
            var newBody = node.Body.WithStatements(node.Body.Statements.Insert(0, checkStatement));
            MethodsInstrumented++;
            return node.WithBody(newBody);
        }

        private static bool AlreadyInstrumented(BlockSyntax body)
        {
            if (body.Statements.Count == 0)
                return false;

            return body.Statements[0] is ExpressionStatementSyntax
            {
                Expression: InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax
                    {
                        Name.Identifier.ValueText: "Check",
                        Expression: MemberAccessExpressionSyntax
                        {
                            Name.Identifier.ValueText: var typeName
                        }
                    }
                }
            } && typeName.StartsWith(HelperBaseName, StringComparison.Ordinal);
        }

        private static StatementSyntax CreateCheckStatement(
            MethodDeclarationSyntax method,
            BlockSyntax body,
            string helperName)
        {
            var openHasNewLine = EndsWithNewLine(body.OpenBraceToken.TrailingTrivia);
            var callText = $"global::Obfy.Runtime.{helperName}.Check();";

            if (!openHasNewLine &&
                (body.Statements.Count == 0 || !StartsWithNewLine(body.Statements[0].GetLeadingTrivia())))
            {
                var prefix = body.OpenBraceToken.TrailingTrivia.Count == 0 ? " " : string.Empty;
                return SyntaxFactory.ParseStatement($"{prefix}{callText} ");
            }

            var indent = DetermineBodyIndent(method, body);
            return SyntaxFactory.ParseStatement($"{indent}{callText}\n");
        }

        private static string DetermineBodyIndent(MethodDeclarationSyntax method, BlockSyntax body)
        {
            if (body.Statements.Count > 0)
            {
                var leading = body.Statements[0].GetLeadingTrivia();
                for (var i = leading.Count - 1; i >= 0; i--)
                {
                    if (leading[i].IsKind(SyntaxKind.WhitespaceTrivia))
                        return leading[i].ToFullString();
                    if (leading[i].IsKind(SyntaxKind.EndOfLineTrivia) || leading[i].IsDirective)
                        break;
                }
            }

            var methodLeading = method.GetLeadingTrivia();
            for (var i = methodLeading.Count - 1; i >= 0; i--)
            {
                if (methodLeading[i].IsKind(SyntaxKind.WhitespaceTrivia))
                    return methodLeading[i].ToFullString() + "    ";
                if (methodLeading[i].IsKind(SyntaxKind.EndOfLineTrivia) || methodLeading[i].IsDirective)
                    break;
            }

            return "    ";
        }

        private static bool EndsWithNewLine(SyntaxTriviaList list)
        {
            if (list.Count == 0)
                return false;
            var last = list[^1];
            if (last.IsKind(SyntaxKind.EndOfLineTrivia) || last.IsDirective)
                return true;
            var text = last.ToFullString();
            return text.EndsWith('\n') || text.EndsWith('\r');
        }

        private static bool StartsWithNewLine(SyntaxTriviaList list)
        {
            if (list.Count == 0)
                return false;
            var first = list[0];
            return first.IsKind(SyntaxKind.EndOfLineTrivia) || first.IsDirective;
        }
    }
}
