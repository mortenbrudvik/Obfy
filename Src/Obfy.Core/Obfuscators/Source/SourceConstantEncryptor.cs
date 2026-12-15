using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Obfuscators.Source;

/// <summary>
/// Encrypts numeric constants (int, long, float, double) in C# source code using Roslyn.
/// </summary>
public class SourceConstantEncryptor : IObfuscator
{
    private const string HelperBaseName = "__ObfyConstantDecryptor";

    private readonly ILogger<SourceConstantEncryptor> _logger;

    public SourceConstantEncryptor(ILogger<SourceConstantEncryptor> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Name => "SourceConstantEncryption";

    /// <inheritdoc/>
    public int Priority => (int)ObfuscationPhase.ConstantEncryption;

    /// <inheritdoc/>
    public bool SupportsTargetType(TargetType targetType) => targetType == TargetType.SourceCode;

    /// <inheritdoc/>
    public bool IsEnabled(ObfySettings settings) => settings.ConstantEncryption.Enabled;

    /// <inheritdoc/>
    public async Task<ObfuscationResult> ObfuscateAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var compilation = context.RequireCompilation();
        var settings = context.Settings.ConstantEncryption;
        var stats = new ObfuscationStatistics();

        _logger.LogDebug("Starting source constant encryption with algorithm {Algorithm}", settings.Algorithm);

        try
        {
            var key = EncryptionHelper.GenerateKey(settings.Algorithm);
            var indexXor = SourceRuntimeHelper.GenerateNonZeroInt32();
            var saltSeed = SourceRuntimeHelper.GenerateNonZeroInt32();

            var newTrees = new List<SyntaxTree>();
            var encryptedEntries = new List<string>();
            var usedTypes = new UsedConstantTypes();

            var helperName = SourceRuntimeHelper.ChooseHelperName(compilation, HelperBaseName);
            var scope = new SourceScope(context.Settings, context.Warnings);
            scope.WarnIfInclusionsMatchedNothing(compilation, context.Warnings);

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                var model = compilation.GetSemanticModel(tree);
                var rewriter = new ConstantEncryptionRewriter(
                    settings,
                    key,
                    indexXor,
                    saltSeed,
                    encryptedEntries,
                    usedTypes,
                    model,
                    helperName,
                    scope);
                var newRoot = rewriter.Visit(root);

                stats.ConstantsEncrypted += rewriter.EncryptedCount;

                newTrees.Add(CSharpSyntaxTree.Create(
                    (CSharpSyntaxNode)newRoot,
                    options: tree.Options as CSharpParseOptions,
                    path: tree.FilePath,
                    encoding: tree.Encoding));
            }

            if (stats.ConstantsEncrypted > 0)
            {
                var helperClass = GenerateDecryptionHelper(
                    helperName,
                    key,
                    indexXor,
                    saltSeed,
                    settings.Algorithm,
                    encryptedEntries,
                    usedTypes);
                SourceRuntimeHelper.AttachHelper(newTrees, compilation, helperName, helperClass);
            }

            var newCompilation = compilation
                .RemoveAllSyntaxTrees()
                .AddSyntaxTrees(newTrees);
            context.Compilation = newCompilation;

            if (stats.ConstantsEncrypted > 0)
            {
                SourceOutputCheck.WarnOnNewErrors(
                    "Source constant encryption", compilation, newCompilation, context.Warnings, cancellationToken);
            }

            _logger.LogInformation("Encrypted {Count} constants in source code", stats.ConstantsEncrypted);

            return ObfuscationResult.Successful(stats);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Source constant encryption failed ({ExceptionType})", ex.GetType().Name);
            return ObfuscationResult.Failed($"Source constant encryption failed: {ex.Message}", ex);
        }
    }

    private sealed class UsedConstantTypes
    {
        public bool HasInt32 { get; set; }
        public bool HasInt64 { get; set; }
        public bool HasSingle { get; set; }
        public bool HasDouble { get; set; }
    }

    private static string GenerateDecryptionHelper(
        string helperName,
        byte[] key,
        int indexXor,
        int saltSeed,
        EncryptionAlgorithm algorithm,
        List<string> encryptedEntries,
        UsedConstantTypes usedTypes)
    {
        var maskedKeyMethod = SourceRuntimeHelper.GenerateMaskedKeyMethod(key);
        var count = encryptedEntries.Count;
        var intCacheLen = usedTypes.HasInt32 ? count : 0;
        var longCacheLen = usedTypes.HasInt64 ? count : 0;
        var floatCacheLen = usedTypes.HasSingle ? count : 0;
        var doubleCacheLen = usedTypes.HasDouble ? count : 0;

        var dataLiteral = BuildDataArrayLiteral(encryptedEntries);
        var callDecryptBytes = algorithm == EncryptionAlgorithm.Aes256
            ? "DecryptBytes(global::System.Convert.FromBase64String(_data[index]), _key)"
            : "DecryptBytes(global::System.Convert.FromBase64String(_data[index]), _key, index)";
        var decryptBytesMethod = algorithm == EncryptionAlgorithm.Aes256
            ? GenerateAesDecryptBytesMethod()
            : GenerateXorDecryptBytesMethod();

        var saltField = algorithm == EncryptionAlgorithm.Xor
            ? $"\n        private const int _saltSeed = {saltSeed.ToString(CultureInfo.InvariantCulture)};"
            : string.Empty;

        return $$"""
            namespace Obfy.Runtime
            {
                internal static class {{helperName}}
                {
                    private static readonly byte[] _key = InitKey();
                    private const int _indexXor = {{indexXor.ToString(CultureInfo.InvariantCulture)}};{{saltField}}
                    private static readonly string[] _data = new string[]
                    {
            {{dataLiteral}}
                    };
                    private static readonly bool[] _init = new bool[{{count.ToString(CultureInfo.InvariantCulture)}}];
                    private static readonly int[] _ci = new int[{{intCacheLen.ToString(CultureInfo.InvariantCulture)}}];
                    private static readonly long[] _cl = new long[{{longCacheLen.ToString(CultureInfo.InvariantCulture)}}];
                    private static readonly float[] _cf = new float[{{floatCacheLen.ToString(CultureInfo.InvariantCulture)}}];
                    private static readonly double[] _cd = new double[{{doubleCacheLen.ToString(CultureInfo.InvariantCulture)}}];
                    private static readonly object _lock = new object();

            {{maskedKeyMethod}}

            {{decryptBytesMethod}}

                    internal static int DecryptInt32(int obfuscatedIndex)
                    {
                        int index = unchecked(obfuscatedIndex ^ _indexXor);
                        lock (_lock)
                        {
                            if (_init[index])
                                return _ci[index];
                            byte[] raw = {{callDecryptBytes}};
                            int value = global::System.BitConverter.ToInt32(raw, 0);
                            _ci[index] = value;
                            _init[index] = true;
                            return value;
                        }
                    }

                    internal static long DecryptInt64(int obfuscatedIndex)
                    {
                        int index = unchecked(obfuscatedIndex ^ _indexXor);
                        lock (_lock)
                        {
                            if (_init[index])
                                return _cl[index];
                            byte[] raw = {{callDecryptBytes}};
                            long value = global::System.BitConverter.ToInt64(raw, 0);
                            _cl[index] = value;
                            _init[index] = true;
                            return value;
                        }
                    }

                    internal static float DecryptSingle(int obfuscatedIndex)
                    {
                        int index = unchecked(obfuscatedIndex ^ _indexXor);
                        lock (_lock)
                        {
                            if (_init[index])
                                return _cf[index];
                            byte[] raw = {{callDecryptBytes}};
                            float value = global::System.BitConverter.ToSingle(raw, 0);
                            _cf[index] = value;
                            _init[index] = true;
                            return value;
                        }
                    }

                    internal static double DecryptDouble(int obfuscatedIndex)
                    {
                        int index = unchecked(obfuscatedIndex ^ _indexXor);
                        lock (_lock)
                        {
                            if (_init[index])
                                return _cd[index];
                            byte[] raw = {{callDecryptBytes}};
                            double value = global::System.BitConverter.ToDouble(raw, 0);
                            _cd[index] = value;
                            _init[index] = true;
                            return value;
                        }
                    }
                }
            }
            """;
    }

    private static string BuildDataArrayLiteral(List<string> entries)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < entries.Count; i++)
        {
            sb.Append("            \"").Append(entries[i]).Append('"');
            if (i + 1 < entries.Count)
                sb.Append(',');
            if (i + 1 < entries.Count)
                sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string GenerateAesDecryptBytesMethod()
    {
        return """
                    private static byte[] DecryptBytes(byte[] data, byte[] key)
                    {
                        using (var aes = global::System.Security.Cryptography.Aes.Create())
                        {
                            aes.Key = key;
                            int ivLen = aes.BlockSize / 8;
                            byte[] iv = new byte[ivLen];
                            global::System.Buffer.BlockCopy(data, 0, iv, 0, ivLen);
                            aes.IV = iv;
                            byte[] ciphertext = new byte[data.Length - ivLen];
                            global::System.Buffer.BlockCopy(data, ivLen, ciphertext, 0, ciphertext.Length);
                            using (var decryptor = aes.CreateDecryptor())
                            {
                                return decryptor.TransformFinalBlock(ciphertext, 0, ciphertext.Length);
                            }
                        }
                    }
            """;
    }

    private static string GenerateXorDecryptBytesMethod()
    {
        return """
                    private static byte[] DecryptBytes(byte[] data, byte[] key, int index)
                    {
                        byte[] result = new byte[data.Length];
                        for (int i = 0; i < data.Length; i++)
                        {
                            unchecked
                            {
                                uint k0 = (uint)key[(int)(((uint)i + (uint)index) % (uint)key.Length)];
                                uint k1 = (uint)key[(int)(((uint)i + (uint)(index * 7) + 13u) % (uint)key.Length)];
                                uint s = (uint)_saltSeed ^ ((uint)index * 0x9E3779B9u) ^ ((uint)i * 0x85EBCA6Bu);
                                s += k0 ^ (k1 << 8);
                                s ^= s >> 15;
                                s *= 0x85EBCA6Bu;
                                s ^= s >> 13;
                                s += (uint)_saltSeed >> 7;
                                s *= 0xC2B2AE35u;
                                s ^= s >> 16;
                                byte ks = (byte)(s ^ (s >> 8));
                                result[i] = (byte)(data[i] ^ ks);
                            }
                        }
                        return result;
                    }
            """;
    }

    private sealed class ConstantEncryptionRewriter : CSharpSyntaxRewriter
    {
        private readonly ConstantEncryptionSettings _settings;
        private readonly byte[] _key;
        private readonly int _indexXor;
        private readonly int _saltSeed;
        private readonly List<string> _encryptedEntries;
        private readonly UsedConstantTypes _usedTypes;
        private readonly SemanticModel _model;
        private readonly SourceScope _scope;
        private readonly ExpressionSyntax _decryptInt32Target;
        private readonly ExpressionSyntax _decryptInt64Target;
        private readonly ExpressionSyntax _decryptSingleTarget;
        private readonly ExpressionSyntax _decryptDoubleTarget;

        public int EncryptedCount { get; private set; }

        public ConstantEncryptionRewriter(
            ConstantEncryptionSettings settings,
            byte[] key,
            int indexXor,
            int saltSeed,
            List<string> encryptedEntries,
            UsedConstantTypes usedTypes,
            SemanticModel model,
            string helperName,
            SourceScope scope)
        {
            _settings = settings;
            _key = key;
            _indexXor = indexXor;
            _saltSeed = saltSeed;
            _encryptedEntries = encryptedEntries;
            _usedTypes = usedTypes;
            _model = model;
            _scope = scope;
            _decryptInt32Target = SyntaxFactory.ParseExpression($"global::Obfy.Runtime.{helperName}.DecryptInt32");
            _decryptInt64Target = SyntaxFactory.ParseExpression($"global::Obfy.Runtime.{helperName}.DecryptInt64");
            _decryptSingleTarget = SyntaxFactory.ParseExpression($"global::Obfy.Runtime.{helperName}.DecryptSingle");
            _decryptDoubleTarget = SyntaxFactory.ParseExpression($"global::Obfy.Runtime.{helperName}.DecryptDouble");
        }

        public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
        {
            if (node.IsKind(SyntaxKind.UnaryMinusExpression) &&
                node.Operand is LiteralExpressionSyntax literal &&
                literal.IsKind(SyntaxKind.NumericLiteralExpression))
            {
                // Rewrite negated literals (including -2147483648 / -9223372036854775808) as a unit;
                // if skipped, do not descend into the inner literal so we never rewrite half of -1 or -2147483648.
                return TryRewriteNumericExpression(node) ?? node;
            }

            return base.VisitPrefixUnaryExpression(node);
        }

        public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
        {
            if (!node.IsKind(SyntaxKind.NumericLiteralExpression))
                return base.VisitLiteralExpression(node);

            return TryRewriteNumericExpression(node) ?? base.VisitLiteralExpression(node);
        }

        private ExpressionSyntax? TryRewriteNumericExpression(ExpressionSyntax expr)
        {
            if (SourceRuntimeHelper.IsInsideObfyHelper(expr))
                return null;

            if (expr.Ancestors().Any(a => a is AttributeArgumentSyntax or AttributeSyntax))
                return null;

            if (MustRemainConstant(expr))
                return null;

            if (SourceRuntimeHelper.IsInsideExpressionTree(expr, _model))
                return null;

            var enclosing = _model.GetEnclosingSymbol(expr.SpanStart);
            if (enclosing != null && _scope.IsExcludedByAttribute(enclosing, ObfuscationFeature.Constants))
                return null;

            if (!_scope.Allows(enclosing))
                return null;

            var typeInfo = _model.GetTypeInfo(expr);
            var exprType = typeInfo.Type;
            var convertedType = typeInfo.ConvertedType;
            if (exprType == null || convertedType == null)
                return null;

            if (convertedType.SpecialType != exprType.SpecialType &&
                convertedType.SpecialType != SpecialType.System_Object)
            {
                return null;
            }

            if (HasConvertedConstantAncestor(expr))
                return null;

            var constVal = _model.GetConstantValue(expr);
            if (!constVal.HasValue || constVal.Value == null)
                return null;

            ExpressionSyntax targetMethod;
            byte[] rawBytes;

            switch (exprType.SpecialType)
            {
                case SpecialType.System_Int32 when _settings.EncryptIntegers && constVal.Value is int intVal:
                    if (ShouldSkipInt32(intVal, _settings))
                        return null;
                    targetMethod = _decryptInt32Target;
                    rawBytes = BitConverter.GetBytes(intVal);
                    _usedTypes.HasInt32 = true;
                    break;

                case SpecialType.System_Int64 when _settings.EncryptLongs && constVal.Value is long longVal:
                    if (ShouldSkipInt64(longVal, _settings))
                        return null;
                    targetMethod = _decryptInt64Target;
                    rawBytes = BitConverter.GetBytes(longVal);
                    _usedTypes.HasInt64 = true;
                    break;

                case SpecialType.System_Single when _settings.EncryptFloats && constVal.Value is float floatVal:
                    if (ShouldSkipSingle(floatVal, _settings))
                        return null;
                    targetMethod = _decryptSingleTarget;
                    rawBytes = BitConverter.GetBytes(floatVal);
                    _usedTypes.HasSingle = true;
                    break;

                case SpecialType.System_Double when _settings.EncryptDoubles && constVal.Value is double doubleVal:
                    if (ShouldSkipDouble(doubleVal, _settings))
                        return null;
                    targetMethod = _decryptDoubleTarget;
                    rawBytes = BitConverter.GetBytes(doubleVal);
                    _usedTypes.HasDouble = true;
                    break;

                default:
                    return null;
            }

            var index = _encryptedEntries.Count;
            var encryptedBytes = _settings.Algorithm == EncryptionAlgorithm.Xor
                ? ConstantEncryptionObfuscator.EncryptBytesXor(rawBytes, _key, index, _saltSeed)
                : EncryptionHelper.EncryptBytes(rawBytes, _key, EncryptionAlgorithm.Aes256);
            _encryptedEntries.Add(Convert.ToBase64String(encryptedBytes));
            EncryptedCount++;

            var obfuscatedIndex = unchecked(index ^ _indexXor);
            var argExpr = SyntaxFactory.ParseExpression(obfuscatedIndex.ToString(CultureInfo.InvariantCulture));
            ExpressionSyntax replacement = SyntaxFactory.InvocationExpression(
                targetMethod,
                SyntaxFactory.ArgumentList(
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.Argument(argExpr))));

            // Inside an interpolation hole, ':' starts a format clause so 'global::' must be parenthesized.
            if (expr.Ancestors().OfType<InterpolationSyntax>().Any())
                replacement = SyntaxFactory.ParenthesizedExpression(replacement);

            return replacement.WithTriviaFrom(expr);
        }

        private bool HasConvertedConstantAncestor(ExpressionSyntax expr)
        {
            for (var current = expr.Parent; current is ExpressionSyntax parentExpr; current = current.Parent)
            {
                if (parentExpr is InitializerExpressionSyntax)
                    break;

                if (!_model.GetConstantValue(parentExpr).HasValue)
                    break;

                var info = _model.GetTypeInfo(parentExpr);
                if (info.Type == null || info.ConvertedType == null)
                    return true;

                if (!SymbolEqualityComparer.Default.Equals(info.Type, info.ConvertedType) &&
                    info.ConvertedType.SpecialType != SpecialType.System_Object)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ShouldSkipInt32(int value, ConstantEncryptionSettings settings)
        {
            if (value == int.MinValue)
                return false;

            var magnitude = value < 0 ? -value : value;
            return magnitude < settings.IntegerThreshold;
        }

        private static bool ShouldSkipInt64(long value, ConstantEncryptionSettings settings)
        {
            if (value == long.MinValue)
                return false;

            var magnitude = value < 0 ? -value : value;
            return magnitude < settings.LongThreshold;
        }

        private static bool ShouldSkipSingle(float value, ConstantEncryptionSettings settings)
        {
            if (!settings.SkipCommonFloats)
                return false;

            return BitConverter.SingleToInt32Bits(value) == 0 ||
                   value == 1.0f ||
                   value == -1.0f ||
                   value == 0.5f ||
                   value == 2.0f;
        }

        private static bool ShouldSkipDouble(double value, ConstantEncryptionSettings settings)
        {
            if (!settings.SkipCommonDoubles)
                return false;

            return BitConverter.DoubleToInt64Bits(value) == 0 ||
                   value == 1.0d ||
                   value == -1.0d ||
                   value == 0.5d ||
                   value == 2.0d;
        }

        private static bool MustRemainConstant(SyntaxNode node)
        {
            SyntaxNode? child = node;
            for (var ancestor = node.Parent; ancestor != null; child = ancestor, ancestor = ancestor.Parent)
            {
                switch (ancestor)
                {
                    case CaseSwitchLabelSyntax:
                    case ConstantPatternSyntax:
                    case RelationalPatternSyntax:
                    case EnumMemberDeclarationSyntax:
                    case FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.FixedKeyword):
                    case InterpolationAlignmentClauseSyntax:
                    case InterpolationFormatClauseSyntax:
                    case AttributeArgumentSyntax:
                    case AttributeSyntax:
                        return true;
                    case GotoStatementSyntax gotoStmt when gotoStmt.IsKind(SyntaxKind.GotoCaseStatement):
                        return true;
                    case StackAllocArrayCreationExpressionSyntax stackAlloc when child == stackAlloc.Type:
                        return true;
                    case ArrayRankSpecifierSyntax rank when rank.Ancestors().Any(
                        static a => a is StackAllocArrayCreationExpressionSyntax):
                        return true;
                    case EqualsValueClauseSyntax equals when IsConstInitializer(equals) || equals.Parent is ParameterSyntax:
                        return true;
                    case WhenClauseSyntax:
                        return false;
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
    }
}
