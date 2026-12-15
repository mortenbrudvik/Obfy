using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Source;

/// <summary>
/// Encrypts string literals in C# source code using Roslyn.
/// </summary>
public class SourceStringEncryptor : IObfuscator
{
    private readonly ILogger<SourceStringEncryptor> _logger;

    public SourceStringEncryptor(ILogger<SourceStringEncryptor> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "SourceStringEncryption";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.StringEncryption;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.SourceCode;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.StringEncryption.Enabled;

    /// <inheritdoc/>
    public async Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var compilation = context.RequireCompilation();
        var settings = context.Settings.StringEncryption;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting source string encryption");

        try
        {
            // Generate encryption key
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);

            var newTrees = new List<SyntaxTree>();
            var encryptedStrings = new List<(string Original, string Encrypted)>();
            var hasUtf8Span = false;

            // A second run over already obfuscated source finds the first run's helper. The new helper
            // gets a free name so the two never collide (CS0101) and each keeps its own key.
            var helperName = SourceRuntimeHelper.ChooseHelperName(compilation, HelperBaseName);
            var scope = new SourceScope(context.Settings, context.Warnings);
            scope.WarnIfInclusionsMatchedNothing(compilation, context.Warnings);

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                var model = compilation.GetSemanticModel(tree);
                var rewriter = new StringEncryptionRewriter(settings, key, encryptedStrings, model, helperName, scope);
                var newRoot = rewriter.Visit(root);

                stats.StringsEncrypted += rewriter.EncryptedCount;
                hasUtf8Span |= rewriter.HasUtf8Span;

                newTrees.Add(CSharpSyntaxTree.Create(
                    (CSharpSyntaxNode)newRoot,
                    options: tree.Options as CSharpParseOptions,
                    path: tree.FilePath,
                    encoding: tree.Encoding));
            }

            // Add decryption helper class if any strings were encrypted
            if (stats.StringsEncrypted > 0)
            {
                var helperClass = GenerateDecryptionHelper(helperName, key, settings.Algorithm, hasUtf8Span);
                SourceRuntimeHelper.AttachHelper(newTrees, compilation, helperName, helperClass);
            }

            var newCompilation = compilation
                .RemoveAllSyntaxTrees()
                .AddSyntaxTrees(newTrees);
            context.Compilation = newCompilation;

            if (stats.StringsEncrypted > 0)
            {
                SourceOutputCheck.WarnOnNewErrors(
                    "Source string encryption", compilation, newCompilation, context.Warnings, cancellationToken);
            }

            _logger.LogInformation("Encrypted {Count} strings in source code", stats.StringsEncrypted);

            return ObfuscationResult.Successful(stats);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Source string encryption failed ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Source string encryption failed: {ex.Message}", ex);
        }
    }

    private const string HelperBaseName = "__ObfyStringDecryptor";

    /// <summary>
    /// The helper is a self-contained namespace: every framework name is global-qualified and it has no
    /// usings, so it can sit in its own file or at the end of a user's file without clashing with user
    /// types (a type called Convert or Buffer, a namespace called System).
    /// </summary>
    private static string GenerateDecryptionHelper(
        string helperName,
        byte[] key,
        EncryptionAlgorithm algorithm,
        bool includeUtf8Span)
    {
        var maskedKeyMethod = SourceRuntimeHelper.GenerateMaskedKeyMethod(key);
        var algorithmCode = algorithm == EncryptionAlgorithm.Aes256
            ? GenerateAesDecryptor()
            : GenerateXorDecryptor();

        var utf8Methods = new System.Text.StringBuilder();
        if (includeUtf8Span)
        {
            utf8Methods.Append("""

                    internal static global::System.ReadOnlySpan<byte> DecryptUtf8(string encrypted)
                    {
                        return global::System.Text.Encoding.UTF8.GetBytes(Decrypt(encrypted));
                    }
            """);
        }

        return $$"""
            namespace Obfy.Runtime
            {
                internal static class {{helperName}}
                {
                    private static readonly byte[] _key = InitKey();
                    private static readonly global::System.Collections.Generic.Dictionary<string, string> _cache = new global::System.Collections.Generic.Dictionary<string, string>(global::System.StringComparer.Ordinal);
                    private static readonly object _cacheLock = new object();

            {{maskedKeyMethod}}

                    internal static string Decrypt(string encrypted)
                    {
                        if (string.IsNullOrEmpty(encrypted)) return encrypted;
                        lock (_cacheLock)
                        {
                            if (_cache.TryGetValue(encrypted, out var cached))
                                return cached;
                        }
                        var data = global::System.Convert.FromBase64String(encrypted);
                        string plain;
            {{algorithmCode}}
                        lock (_cacheLock)
                        {
                            _cache[encrypted] = plain;
                        }
                        return plain;
                    }{{utf8Methods}}
                }
            }
            """;
    }

    private static string GenerateAesDecryptor()
    {
        return """
                        using (var aes = global::System.Security.Cryptography.Aes.Create())
                        {
                            aes.Key = _key;
                            var iv = new byte[aes.BlockSize / 8];
                            global::System.Buffer.BlockCopy(data, 0, iv, 0, iv.Length);
                            aes.IV = iv;
                            var ciphertext = new byte[data.Length - iv.Length];
                            global::System.Buffer.BlockCopy(data, iv.Length, ciphertext, 0, ciphertext.Length);
                            using (var decryptor = aes.CreateDecryptor())
                            {
                                var decrypted = decryptor.TransformFinalBlock(ciphertext, 0, ciphertext.Length);
                                var chars = new char[decrypted.Length / 2];
                                for (int i = 0; i < chars.Length; i++)
                                    chars[i] = (char)(decrypted[i * 2] | (decrypted[(i * 2) + 1] << 8));
                                plain = new string(chars);
                            }
                        }
            """;
    }

    private static string GenerateXorDecryptor()
    {
        return """
                        var result = new byte[data.Length];
                        for (int i = 0; i < data.Length; i++)
                            result[i] = (byte)(data[i] ^ _key[i % _key.Length]);
                        var chars = new char[result.Length / 2];
                        for (int i = 0; i < chars.Length; i++)
                            chars[i] = (char)(result[i * 2] | (result[(i * 2) + 1] << 8));
                        plain = new string(chars);
            """;
    }

    private class StringEncryptionRewriter : CSharpSyntaxRewriter
    {
        private readonly StringEncryptionSettings _settings;
        private readonly byte[] _key;
        private readonly List<(string Original, string Encrypted)> _encryptedStrings;
        private readonly SemanticModel _model;
        private readonly ExpressionSyntax _decryptTarget;
        private readonly ExpressionSyntax _decryptUtf8Target;
        private readonly SourceScope _scope;

        public int EncryptedCount { get; private set; }
        public bool HasUtf8Span { get; private set; }

        public StringEncryptionRewriter(
            StringEncryptionSettings settings,
            byte[] key,
            List<(string Original, string Encrypted)> encryptedStrings,
            SemanticModel model,
            string helperName,
            SourceScope scope)
        {
            _settings = settings;
            _key = key;
            _encryptedStrings = encryptedStrings;
            _model = model;
            // global:: so a user namespace or type called Obfy cannot capture the name.
            _decryptTarget = SyntaxFactory.ParseExpression($"global::Obfy.Runtime.{helperName}.Decrypt");
            _decryptUtf8Target = SyntaxFactory.ParseExpression($"global::Obfy.Runtime.{helperName}.DecryptUtf8");
            _scope = scope;
        }

        private static bool IsInsideUtf8Concatenation(SyntaxNode node)
        {
            SyntaxNode current = node;
            while (current.Parent is ParenthesizedExpressionSyntax parenthesized)
                current = parenthesized;

            return current.Parent is BinaryExpressionSyntax binary &&
                   binary.IsKind(SyntaxKind.AddExpression);
        }

        public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
        {
            var isUtf8 = node.IsKind(SyntaxKind.Utf8StringLiteralExpression);
            if (!node.IsKind(SyntaxKind.StringLiteralExpression) && !isUtf8)
                return base.VisitLiteralExpression(node);

            if (isUtf8 && IsInsideUtf8Concatenation(node))
                return base.VisitLiteralExpression(node);

            if (node.Ancestors().Any(a => a is AttributeArgumentSyntax or AttributeSyntax))
                return base.VisitLiteralExpression(node);

            if (SourceRuntimeHelper.IsInsideObfyHelper(node))
                return base.VisitLiteralExpression(node);

            if (SourceRuntimeHelper.IsInsideExpressionTree(node, _model))
                return base.VisitLiteralExpression(node);

            var enclosing = _model.GetEnclosingSymbol(node.SpanStart);
            if (enclosing != null && _scope.IsExcludedByAttribute(enclosing, ObfuscationFeature.Strings))
                return base.VisitLiteralExpression(node);

            if (!_scope.Allows(enclosing))
                return base.VisitLiteralExpression(node);

            var value = node.Token.ValueText;

            if (!_settings.EncryptConstantStrings)
                return base.VisitLiteralExpression(node);

            if (string.IsNullOrEmpty(value) || value.Length < _settings.MinStringLength)
                return base.VisitLiteralExpression(node);

            if (MustRemainConstant(node))
                return base.VisitLiteralExpression(node);

            ExpressionSyntax targetExpression;
            if (isUtf8)
            {
                var typeInfo = _model.GetTypeInfo(node);
                var targetType = typeInfo.ConvertedType ?? typeInfo.Type;
                if (targetType is INamedTypeSymbol
                    {
                        Name: "ReadOnlySpan",
                        TypeArguments.Length: 1
                    } spanType &&
                    spanType.ContainingNamespace?.ToDisplayString() == "System" &&
                    spanType.TypeArguments[0].SpecialType == SpecialType.System_Byte)
                {
                    targetExpression = _decryptUtf8Target;
                    HasUtf8Span = true;
                }
                else
                {
                    return base.VisitLiteralExpression(node);
                }
            }
            else
            {
                targetExpression = _decryptTarget;
            }

            // Encrypt the string
            var encrypted = EncryptionHelper.EncryptToBase64(value, _key, _settings.Algorithm);
            _encryptedStrings.Add((value, encrypted));
            EncryptedCount++;

            // Inside an interpolation hole a ':' starts the format clause, so the '::' of "global::" would
            // end the hole early. Parentheses keep the whole call in the hole.
            ExpressionSyntax replacement = CreateDecryptCall(targetExpression, encrypted);
            if (node.Ancestors().OfType<InterpolationSyntax>().Any())
                replacement = SyntaxFactory.ParenthesizedExpression(replacement);

            return replacement.WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitInterpolatedStringExpression(InterpolatedStringExpressionSyntax node)
        {
            if (SourceRuntimeHelper.IsInsideExpressionTree(node, _model))
                return node;

            // Visit the holes first: string literals nested in them (and nested interpolated strings)
            // are rewritten on their own, whether or not this string's own text is encrypted.
            var visited = (InterpolatedStringExpressionSyntax)base.VisitInterpolatedStringExpression(node)!;

            if (!_settings.EncryptConstantStrings)
                return visited;

            if (node.Ancestors().Any(a => a is AttributeArgumentSyntax or AttributeSyntax))
                return visited;

            if (SourceRuntimeHelper.IsInsideObfyHelper(node))
                return visited;

            var enclosing = _model.GetEnclosingSymbol(node.SpanStart);
            if (enclosing != null && _scope.IsExcludedByAttribute(enclosing, ObfuscationFeature.Strings))
                return visited;

            if (!_scope.Allows(enclosing))
                return visited;

            if (MustRemainConstant(node))
                return visited;

            // Raw interpolated strings can use "$$" (holes are "{{x}}") and have their own brace and
            // indentation rules, so a text part cannot be swapped for a hole safely. Leave them as written.
            if (node.StringStartToken.Kind() is SyntaxKind.InterpolatedSingleLineRawStringStartToken
                or SyntaxKind.InterpolatedMultiLineRawStringStartToken)
                return visited;

            // Only a plain string target. FormattableString / IFormattable consumers (for example
            // parameterized SQL builders) read the format string, and interpolated string handlers
            // receive the literal parts, so changing the parts would change what they see.
            var convertedType = _model.GetTypeInfo(node).ConvertedType;
            if (convertedType == null || convertedType.SpecialType is not (SpecialType.System_String or SpecialType.System_Object))
                return visited;

            // The text parts become holes ({Decrypt("...")}) and every original hole is kept exactly
            // as written, so its format specifier, alignment and ToString behavior are untouched.
            // Joining the parts with "+" would instead add adjacent numeric/char/TimeSpan holes.
            var contents = new List<InterpolatedStringContentSyntax>();
            var encryptedAny = false;
            var isVerbatim = visited.StringStartToken.IsKind(SyntaxKind.InterpolatedVerbatimStringStartToken);

            foreach (var content in visited.Contents)
            {
                if (content is InterpolatedStringTextSyntax text)
                {
                    // Decode from Token.Text rather than ValueText: ValueText keeps literal "{{"/"}}"
                    // doubled while unescaping "\u007b" -> "{", which would collapse "\u007b\u007b" into "{".
                    if (!TryDecodeInterpolatedText(text.TextToken.Text, isVerbatim, out var value) ||
                        string.IsNullOrEmpty(value) ||
                        value.Length < _settings.MinStringLength)
                    {
                        contents.Add(text);
                        continue;
                    }

                    var encrypted = EncryptionHelper.EncryptToBase64(value, _key, _settings.Algorithm);
                    _encryptedStrings.Add((value, encrypted));
                    EncryptedCount++;
                    encryptedAny = true;
                    // Parenthesized: a bare "global::" inside a hole would be cut at the first ':'.
                    contents.Add(SyntaxFactory.Interpolation(
                        SyntaxFactory.ParenthesizedExpression(CreateDecryptCall(_decryptTarget, encrypted))));
                }
                else
                {
                    contents.Add(content);
                }
            }

            return encryptedAny
                ? visited.WithContents(SyntaxFactory.List(contents))
                : visited;
        }

        private static bool TryDecodeInterpolatedText(string rawText, bool isVerbatim, out string decoded)
        {
            var sb = new System.Text.StringBuilder(rawText.Length);
            for (var i = 0; i < rawText.Length;)
            {
                var ch = rawText[i];
                if (ch is '{' or '}')
                {
                    if (i + 1 < rawText.Length && rawText[i + 1] == ch)
                    {
                        sb.Append(ch);
                        i += 2;
                        continue;
                    }

                    decoded = string.Empty;
                    return false;
                }

                if (isVerbatim)
                {
                    if (ch == '"' && i + 1 < rawText.Length && rawText[i + 1] == '"')
                    {
                        sb.Append('"');
                        i += 2;
                        continue;
                    }

                    sb.Append(ch);
                    i++;
                    continue;
                }

                if (ch != '\\')
                {
                    sb.Append(ch);
                    i++;
                    continue;
                }

                if (!TryReadEscapeSequence(rawText, ref i, sb))
                {
                    decoded = string.Empty;
                    return false;
                }
            }

            decoded = sb.ToString();
            return true;
        }

        private static bool TryReadEscapeSequence(string rawText, ref int index, System.Text.StringBuilder sb)
        {
            index++;
            if (index >= rawText.Length)
                return false;

            var esc = rawText[index++];
            switch (esc)
            {
                case '\'': sb.Append('\''); return true;
                case '"': sb.Append('"'); return true;
                case '\\': sb.Append('\\'); return true;
                case '0': sb.Append('\0'); return true;
                case 'a': sb.Append('\a'); return true;
                case 'b': sb.Append('\b'); return true;
                case 'e': sb.Append('\u001b'); return true;
                case 'f': sb.Append('\f'); return true;
                case 'n': sb.Append('\n'); return true;
                case 'r': sb.Append('\r'); return true;
                case 't': sb.Append('\t'); return true;
                case 'v': sb.Append('\v'); return true;
                case 'u':
                    if (!TryReadHexDigits(rawText, ref index, 4, 4, out var codeUnit))
                        return false;
                    sb.Append((char)codeUnit);
                    return true;
                case 'x':
                    if (!TryReadHexDigits(rawText, ref index, 1, 4, out var hexChar))
                        return false;
                    sb.Append((char)hexChar);
                    return true;
                case 'U':
                    if (!TryReadHexDigits(rawText, ref index, 8, 8, out var codePoint))
                        return false;
                    if (codePoint > 0x10FFFF || (codePoint >= 0xD800 && codePoint <= 0xDFFF))
                        return false;
                    sb.Append(char.ConvertFromUtf32((int)codePoint));
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryReadHexDigits(string rawText, ref int index, int minDigits, int maxDigits, out uint value)
        {
            value = 0;
            var count = 0;
            while (count < maxDigits && index < rawText.Length && TryHexValue(rawText[index], out var digit))
            {
                value = (value << 4) | digit;
                index++;
                count++;
            }

            return count >= minDigits;
        }

        private static bool TryHexValue(char ch, out uint digit)
        {
            if (ch is >= '0' and <= '9')
            {
                digit = (uint)(ch - '0');
                return true;
            }
            if (ch is >= 'a' and <= 'f')
            {
                digit = (uint)(ch - 'a' + 10);
                return true;
            }
            if (ch is >= 'A' and <= 'F')
            {
                digit = (uint)(ch - 'A' + 10);
                return true;
            }

            digit = 0;
            return false;
        }

        private static bool MustRemainConstant(SyntaxNode node)
        {
            foreach (var ancestor in node.Ancestors())
            {
                switch (ancestor)
                {
                    case CaseSwitchLabelSyntax:
                    case ConstantPatternSyntax:
                        return true;
                    case EqualsValueClauseSyntax equals when IsConstInitializer(equals) || equals.Parent is ParameterSyntax:
                        return true;
                }
            }

            return false;
        }

        private static bool IsConstInitializer(EqualsValueClauseSyntax equals)
        {
            if (equals.Parent is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration })
                return false;

            return declaration.Parent switch
            {
                LocalDeclarationStatementSyntax local => local.IsConst,
                FieldDeclarationSyntax field => field.Modifiers.Any(SyntaxKind.ConstKeyword),
                _ => false
            };
        }

        private static InvocationExpressionSyntax CreateDecryptCall(ExpressionSyntax target, string encrypted)
        {
            return SyntaxFactory.InvocationExpression(
                target,
                SyntaxFactory.ArgumentList(
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.Argument(
                            SyntaxFactory.LiteralExpression(
                                SyntaxKind.StringLiteralExpression,
                                SyntaxFactory.Literal(encrypted))))));
        }
    }
}
