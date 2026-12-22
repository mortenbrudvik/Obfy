using System.Diagnostics;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Autofac;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Source;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Shouldly;
using static Obfy.Tests.SourceRvTestSupport;

namespace Obfy.Tests;

/// <summary>
/// Source-obfuscator parity suite (OBF-045): verifies Roslyn compilation with zero errors/warnings
/// and identical runtime execution across <see cref="SourceConstantEncryptor"/>,
/// <see cref="SourceMetadataRemoval"/>, <see cref="SourceAntiDebug"/>,
/// <see cref="SourceControlFlowObfuscator"/>, and <see cref="SourceStringEncryptor"/>.
/// </summary>
public class Wave3SourceParityTests
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> FullReferences = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    private static CSharpCompilation CreateCleanCompilation(
        string source,
        LanguageVersion languageVersion = LanguageVersion.Latest,
        bool checkOverflow = false,
        bool allowUnsafe = false,
        string[]? preprocessorSymbols = null)
    {
        return CreateCleanCompilation(
            [("input.cs", source)],
            languageVersion,
            checkOverflow,
            allowUnsafe,
            preprocessorSymbols);
    }

    private static CSharpCompilation CreateCleanCompilation(
        (string Path, string Source)[] files,
        LanguageVersion languageVersion = LanguageVersion.Latest,
        bool checkOverflow = false,
        bool allowUnsafe = false,
        string[]? preprocessorSymbols = null)
    {
        var parseOptions = new CSharpParseOptions(languageVersion, preprocessorSymbols: preprocessorSymbols);
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, parseOptions, f.Path))
            .ToList();

        var nullableMode = languageVersion >= LanguageVersion.CSharp8
            ? NullableContextOptions.Enable
            : NullableContextOptions.Disable;

        return CSharpCompilation.Create(
            "Wave3SourceParityAssembly",
            trees,
            FullReferences.Value,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                checkOverflow: checkOverflow,
                allowUnsafe: allowUnsafe,
                nullableContextOptions: nullableMode));
    }

    private static void ShouldCompileWithZeroWarnings(Compilation compilation)
    {
        var roundTripped = RoundTrip(compilation);
        var diagnostics = roundTripped.GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToList();
        diagnostics.ShouldBeEmpty(ErrorText(diagnostics));
    }

    private static bool CanSafelyExecuteAntiDebugInProcess() =>
        !Debugger.IsAttached &&
        !Debugger.IsLogging() &&
        Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") != "1" &&
        Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") != "1";

    #region SourceConstantEncryptor

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task SourceConstantEncryptor_EncryptsIntLongFloatDouble_UnderXorAndAes256_AndExecutesIdentically(
        EncryptionAlgorithm algorithm)
    {
        const string source = """
            public static class NumericLedger
            {
                public static int SumInts(int seed) => seed + 1234567 - (-891011) + (int.MinValue == -2147483648 ? 42 : 0);
                public static int MinInt() => -2147483648;
                public static long SumLongs(long seed) => seed + 9876543210123L - (-456789012345L);
                public static long MinLong() => -9223372036854775808L;
                public static float ScaleFloat(float x) => (x * 12.75f) + (-3.25f);
                public static double ComputeCircle(double r) => r * r * 3.141592653589793 + (-2.718281828459045);
                public static string Interpolate(int v) => $"total:{v + 77777}";
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ConstantEncryption =
            {
                Enabled = true,
                Algorithm = algorithm,
                EncryptIntegers = true,
                EncryptLongs = true,
                EncryptFloats = true,
                EncryptDoubles = true,
                IntegerThreshold = 2,
                LongThreshold = 2
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceConstantEncryptor(NullLogger<SourceConstantEncryptor>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThanOrEqualTo(10);
        context.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("__ObfyConstantDecryptor");
        output.ShouldContain("DecryptInt32");
        output.ShouldContain("DecryptInt64");
        output.ShouldContain("DecryptSingle");
        output.ShouldContain("DecryptDouble");
        output.ShouldContain("InitKey()");
        output.ShouldNotContain("1234567");
        output.ShouldNotContain("891011");
        output.ShouldNotContain("9876543210123");
        output.ShouldNotContain("456789012345");
        output.ShouldNotContain("12.75f");
        output.ShouldNotContain("3.141592653589793");
        output.ShouldNotContain("77777");

        // Key must be masked in InitKey(), never embedded as a plaintext FromBase64String key literal.
        var initKeyMatch = Regex.Match(output, @"private static byte\[\] InitKey\(\)[\s\S]*?return k;\s*\}");
        initKeyMatch.Success.ShouldBeTrue();
        initKeyMatch.Value.ShouldNotContain("FromBase64String");

        var obf = context.Compilation!;
        Invoke(obf, "NumericLedger", "SumInts", 10).ShouldBe(10 + 1234567 - (-891011) + 42);
        Invoke(obf, "NumericLedger", "MinInt").ShouldBe(int.MinValue);
        Invoke(obf, "NumericLedger", "SumLongs", 500L).ShouldBe(500L + 9876543210123L - (-456789012345L));
        Invoke(obf, "NumericLedger", "MinLong").ShouldBe(long.MinValue);
        ((float)Invoke(obf, "NumericLedger", "ScaleFloat", 4.0f)!).ShouldBe((4.0f * 12.75f) + (-3.25f), 1e-6f);
        ((double)Invoke(obf, "NumericLedger", "ComputeCircle", 2.5)!).ShouldBe(2.5 * 2.5 * 3.141592653589793 - 2.718281828459045, 1e-12);
        Invoke(obf, "NumericLedger", "Interpolate", 23).ShouldBe("total:77800");
    }

    [Fact]
    public async Task SourceConstantEncryptor_SkipsConstantsEnumsCasesDefaultsAttributesExpressionsQueryablesAndNarrowing()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Linq.Expressions;

            [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
            public sealed class TagValueAttribute : Attribute
            {
                public int Code { get; }
                public TagValueAttribute(int code) => Code = code;
            }

            public enum HttpCode
            {
                Ok = 200,
                NotFound = 404
            }

            [TagValue(9001)]
            public static class GuardedConstants
            {
                public const int ConstInt = 4242;
                public const long ConstLong = 999999L;

                [TagValue(6543)]
                public static int SwitchAndDefault(int code, int opt = 3456)
                {
                    switch (code)
                    {
                        case 1234:
                            return opt + 4321;
                        default:
                            return ConstInt;
                    }
                }

                public static string PatternAndWhen(int v)
                {
                    if (v is 5678)
                        return "exact";
                    switch (v)
                    {
                        case int n when n > 8888:
                            return "large";
                        default:
                            return v switch
                            {
                                7777 => "arm",
                                _ => "other"
                            };
                    }
                }

                public static int NarrowingAndSmall(byte extra)
                {
                    byte b = 42;
                    short s = 300;
                    sbyte sb = -12;
                    ushort us = 500;
                    byte folded = 100 + 20;
                    decimal dec = 123m;
                    int zero = 0;
                    int one = 1;
                    int negOne = -1;
                    float cf = 1.0f + 0.5f;
                    double cd = 2.0d - 1.0d;
                    return b + s + sb + us + folded + (int)dec + zero + one + negOne + (int)cf + (int)cd + extra;
                }

                public static bool EvalExpression(int x)
                {
                    Expression<Func<int, bool>> expr = n => n > 1357;
                    return expr.Compile()(x);
                }

                public static int[] QueryableFilter(int[] items)
                {
                    IQueryable<int> q1 = items.AsQueryable().Where(x => x > 2468);
                    IQueryable<int> q2 = from x in q1
                                         where x < 3579
                                         select x + 4680;
                    return q2.ToArray();
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ConstantEncryption =
            {
                Enabled = true,
                Algorithm = EncryptionAlgorithm.Xor,
                IntegerThreshold = 2,
                SkipCommonFloats = true,
                SkipCommonDoubles = true
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceConstantEncryptor(NullLogger<SourceConstantEncryptor>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        // Must remain constant or un-encrypted:
        output.ShouldContain("Ok = 200");
        output.ShouldContain("NotFound = 404");
        output.ShouldContain("TagValue(9001)");
        output.ShouldContain("TagValue(6543)");
        output.ShouldContain("ConstInt = 4242");
        output.ShouldContain("ConstLong = 999999L");
        output.ShouldContain("int opt = 3456");
        output.ShouldContain("case 1234:");
        output.ShouldContain("v is 5678");
        output.ShouldContain("7777 =>");
        output.ShouldContain("byte b = 42");
        output.ShouldContain("short s = 300");
        output.ShouldContain("sbyte sb = -12");
        output.ShouldContain("ushort us = 500");
        output.ShouldContain("byte folded = 100 + 20");
        output.ShouldContain("n > 1357");
        output.ShouldContain("x > 2468");
        output.ShouldContain("x < 3579");
        output.ShouldContain("x + 4680");

        // Must be encrypted (when clause & return expression):
        output.ShouldNotContain("4321");
        output.ShouldNotContain("8888");

        var obf = context.Compilation!;
        Invoke(obf, "GuardedConstants", "SwitchAndDefault", 1234, 3456).ShouldBe(3456 + 4321);
        Invoke(obf, "GuardedConstants", "SwitchAndDefault", 999, 10).ShouldBe(4242);
        Invoke(obf, "GuardedConstants", "PatternAndWhen", 5678).ShouldBe("exact");
        Invoke(obf, "GuardedConstants", "PatternAndWhen", 9000).ShouldBe("large");
        Invoke(obf, "GuardedConstants", "PatternAndWhen", 7777).ShouldBe("arm");
        Invoke(obf, "GuardedConstants", "PatternAndWhen", 12).ShouldBe("other");
        Invoke(obf, "GuardedConstants", "NarrowingAndSmall", (byte)5).ShouldBe(42 + 300 - 12 + 500 + 120 + 123 + 0 + 1 - 1 + 1 + 1 + 5);
        Invoke(obf, "GuardedConstants", "EvalExpression", 2000).ShouldBe(true);
        Invoke(obf, "GuardedConstants", "EvalExpression", 100).ShouldBe(false);
        ((int[])Invoke(obf, "GuardedConstants", "QueryableFilter", new object[] { new[] { 1000, 2500, 3000, 4000 } })!)
            .ShouldBe([2500 + 4680, 3000 + 4680]);
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task SourceConstantEncryptor_CompilesUnderCSharp73WithZeroWarnings_AndExecutesIdentically(
        EncryptionAlgorithm algorithm)
    {
        const string source = """
            namespace LegacyApp
            {
                public static class LegacyCalc
                {
                    public static double Compute(int factor)
                    {
                        int a = 4096;
                        long b = 10000000000L;
                        float c = 6.25f;
                        double d = 18.75;
                        return (factor * a) + (double)b + (double)c + d;
                    }
                }
            }
            """;

        var compilation = CreateCleanCompilation(source, LanguageVersion.CSharp7_3);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ConstantEncryption =
            {
                Enabled = true,
                Algorithm = algorithm,
                IntegerThreshold = 2,
                LongThreshold = 2
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceConstantEncryptor(NullLogger<SourceConstantEncryptor>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBe(4);
        context.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var expected = (3 * 4096) + (double)10000000000L + (double)6.25f + 18.75;
        ((double)Invoke(context.Compilation!, "LegacyCalc", "Compute", 3)!).ShouldBe(expected, 1e-6);
    }

    [Fact]
    public async Task SourceConstantEncryptor_SkipsUnsafeFixedBufferSize_AndEncryptsMethodBodyConstants()
    {
        const string source = """
            public unsafe struct FixedPacket
            {
                public fixed int Header[16];

                public static int Tag(int seed)
                {
                    int magic = 98765;
                    return seed ^ magic;
                }
            }
            """;

        var compilation = CreateCleanCompilation(source, allowUnsafe: true);
        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, new ObfySettings
        {
            ConstantEncryption = { Enabled = true, IntegerThreshold = 2 }
        });
        var result = await new SourceConstantEncryptor(NullLogger<SourceConstantEncryptor>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBe(1);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("Header[16]");
        output.ShouldNotContain("98765");
        Invoke(context.Compilation!, "FixedPacket", "Tag", 123).ShouldBe(123 ^ 98765);
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task SourceConstantEncryptor_CheckOverflowTrue_DoesNotThrowOverflowException_AndExecutesIdentically(
        EncryptionAlgorithm algorithm)
    {
        const string source = """
            public static class OverflowCheckedConstants
            {
                public static long Compute(int seed)
                {
                    int a = 0x13572468;
                    int b = -0x24681357;
                    long c = 0x1122334455667788L;
                    float f = 123.456f;
                    double d = -789.125d;
                    return (long)seed + a + b + c + (long)f + (long)d;
                }
            }
            """;

        var compilation = CreateCleanCompilation(source, checkOverflow: true);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ConstantEncryption =
            {
                Enabled = true,
                Algorithm = algorithm,
                IntegerThreshold = 2,
                LongThreshold = 2
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceConstantEncryptor(NullLogger<SourceConstantEncryptor>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ConstantsEncrypted.ShouldBe(5);
        context.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        long expected = 42L + 0x13572468 + (-0x24681357) + 0x1122334455667788L + (long)123.456f + (long)(-789.125d);
        Invoke(context.Compilation!, "OverflowCheckedConstants", "Compute", 42).ShouldBe(expected);
    }

    #endregion

    #region SourceMetadataRemoval

    [Fact]
    public async Task SourceMetadataRemoval_StripsCommentsXmlDocsAndRegions_PreservesDirectives_AndDoesNotFuseTokens()
    {
        const string source = """
            #nullable enable
            #pragma warning disable CS0168
            using System;

            namespace Sample
            {
                /// <summary>
                /// Single-line XML documentation comment.
                /// </summary>
                /**
                 * Multi-line XML documentation comment.
                 */
                public static class TokenSafety
                {
                    // Standalone line comment
                    /* Multi-line
                       block comment */
                    #region Calculation Region
                    public static int Compute(int seed)
                    {
                        int unusedLocal;
                        int/*inline*/x = seed + 1; // trailing comment
                        int/**doc*/y = 10;
                        int z = x+/*no-fuse*/+y;
            #if DEBUG
                        z += 100;
            #elif RELEASE
                        z += 200;
            #else
                        z += 300;
            #endif
                        return/*ret*/z;
                    }
                    #endregion
                }
            }
            #pragma warning restore CS0168
            #nullable restore
            """;

        var compilation = CreateCleanCompilation(source, preprocessorSymbols: ["DEBUG"]);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Metadata = { RemoveDebugInfo = true, StripDocumentation = true }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceMetadataRemoval(NullLogger<SourceMetadataRemoval>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MetadataItemsRemoved.ShouldBeGreaterThanOrEqualTo(10);
        context.Warnings.ShouldBeEmpty();

        var output = SourceOf(context);
        output.ShouldNotContain("Single-line XML documentation");
        output.ShouldNotContain("Multi-line XML documentation");
        output.ShouldNotContain("Standalone line comment");
        output.ShouldNotContain("block comment");
        output.ShouldNotContain("trailing comment");
        output.ShouldNotContain("inline");
        output.ShouldNotContain("no-fuse");
        output.ShouldNotContain("#region");
        output.ShouldNotContain("#endregion");

        // Compiler/conditional directives preserved intact:
        output.ShouldContain("#nullable enable");
        output.ShouldContain("#nullable restore");
        output.ShouldContain("#pragma warning disable CS0168");
        output.ShouldContain("#pragma warning restore CS0168");
        output.ShouldContain("#if DEBUG");
        output.ShouldContain("#elif RELEASE");
        output.ShouldContain("#else");
        output.ShouldContain("#endif");

        // Adjacent tokens separated only by stripped comments did not fuse:
        output.ShouldNotContain("intx");
        output.ShouldNotContain("inty");
        output.ShouldNotContain("returnz");
        output.ShouldNotContain("++");

        // Compiles cleanly under both DEBUG and RELEASE and returns identical values:
        ShouldCompileWithZeroWarnings(context.Compilation!);
        Invoke(context.Compilation!, "TokenSafety", "Compute", 5).ShouldBe(6 + 10 + 100);

        var releaseTree = CSharpSyntaxTree.ParseText(
            output,
            new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: ["RELEASE"]));
        var releaseCompilation = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(releaseTree);
        ShouldCompileWithZeroWarnings(releaseCompilation);
        Invoke(releaseCompilation, "TokenSafety", "Compute", 5).ShouldBe(6 + 10 + 200);
    }

    [Fact]
    public async Task SourceMetadataRemoval_RespectsStripDocumentationAndRemoveDebugInfoSeparately()
    {
        const string source = """
            /// <summary>Doc</summary>
            public static class SplitFlags
            {
                // Code comment
                #region Helpers
                public static int Ping() => 7;
                #endregion
            }
            """;

        // 1. StripDocumentation only -> XML doc removed, code comment + region preserved.
        var docOnlyCtx = PipelineContext.ForSourceCode(
            CreateCleanCompilation(source),
            new ObfySettings { Metadata = { StripDocumentation = true, RemoveDebugInfo = false } });
        (await new SourceMetadataRemoval(NullLogger<SourceMetadataRemoval>.Instance).ObfuscateAsync(docOnlyCtx))
            .Success.ShouldBeTrue();
        var docOnlyOut = SourceOf(docOnlyCtx);
        docOnlyOut.ShouldNotContain("<summary>Doc</summary>");
        docOnlyOut.ShouldContain("// Code comment");
        docOnlyOut.ShouldContain("#region Helpers");
        docOnlyOut.ShouldContain("#endregion");

        // 2. RemoveDebugInfo only -> code comment + region removed, XML doc preserved.
        var debugOnlyCtx = PipelineContext.ForSourceCode(
            CreateCleanCompilation(source),
            new ObfySettings { Metadata = { StripDocumentation = false, RemoveDebugInfo = true } });
        (await new SourceMetadataRemoval(NullLogger<SourceMetadataRemoval>.Instance).ObfuscateAsync(debugOnlyCtx))
            .Success.ShouldBeTrue();
        var debugOnlyOut = SourceOf(debugOnlyCtx);
        debugOnlyOut.ShouldContain("/// <summary>Doc</summary>");
        debugOnlyOut.ShouldNotContain("// Code comment");
        debugOnlyOut.ShouldNotContain("#region Helpers");
        debugOnlyOut.ShouldNotContain("#endregion");
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task SourceMetadataRemoval_MultiLineCommentBeforePreprocessorDirective_PreservesLineBreakAndAvoidsCs1040(
        string newline)
    {
        var source = string.Join(
            newline,
            "public static class DirectiveBoundary",
            "{",
            "    public static int Evaluate()",
            "    {",
            $"        int x = 1; /* line 1{newline}line 2 */",
            "#if true",
            "        x += 1;",
            "#endif",
            $"        int y = 2; /* trailing 1{newline}trailing 2 */ // note",
            "#if true",
            "        x += y;",
            "#endif",
            $"        /** doc 1{newline}doc 2 */",
            "#if true",
            "        x += 3;",
            "#endif",
            "        return x;",
            "    }",
            "}");

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, new ObfySettings
        {
            Metadata = { RemoveDebugInfo = true, StripDocumentation = true }
        });
        var result = await new SourceMetadataRemoval(NullLogger<SourceMetadataRemoval>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MetadataItemsRemoved.ShouldBe(4);
        context.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldNotContain("line 1");
        output.ShouldNotContain("trailing 1");
        output.ShouldNotContain("// note");
        output.ShouldNotContain("doc 1");
        output.ShouldContain("#if true");
        Invoke(context.Compilation!, "DirectiveBoundary", "Evaluate").ShouldBe(7);
    }

    #endregion

    #region SourceAntiDebug

    [Theory]
    [InlineData(RuntimeProfile.Default, true)]
    [InlineData(RuntimeProfile.NativeAot, false)]
    [InlineData(RuntimeProfile.UnityIl2Cpp, false)]
    [InlineData(RuntimeProfile.BlazorWasm, false)]
    public async Task SourceAntiDebug_InjectsCheckAndHonorsProfileKernel32Gating(
        RuntimeProfile profile, bool expectKernel32)
    {
        const string source = """
            using System.Reflection;

            public static class ProtectedOps
            {
                public static int Calculate(int a, int b)
                {
                    return (a * 3) + b;
                }

                [Obfuscation(Exclude = true)]
                public static int Uninstrumented(int x)
                {
                    return x + 1;
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            Protection = { AntiDebug = true }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var obfuscator = new SourceAntiDebug(NullLogger<SourceAntiDebug>.Instance);
        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(1);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var expectedHelper = SourceRuntimeHelper.ChooseHelperName(compilation, "__ObfyAntiDebug");
        var output = SourceOf(context);
        output.ShouldContain($"global::Obfy.Runtime.{expectedHelper}.Check();");
        output.ShouldContain($"internal static class {expectedHelper}");

        if (expectKernel32)
        {
            output.ShouldContain("kernel32.dll");
            output.ShouldContain("IsDebuggerPresent");
            output.ShouldContain("CheckRemoteDebuggerPresent");
            context.Warnings.ShouldBeEmpty();
        }
        else
        {
            output.ShouldNotContain("kernel32");
            output.ShouldNotContain("IsDebuggerPresent");
            output.ShouldNotContain("CheckRemoteDebuggerPresent");
            context.Warnings.ShouldContain(w => w.Contains("kernel32", StringComparison.OrdinalIgnoreCase));
        }

        // Re-running must not duplicate Check() on the already-instrumented method.
        var secondRun = await obfuscator.ObfuscateAsync(context);
        secondRun.Success.ShouldBeTrue(secondRun.ErrorMessage);
        secondRun.Statistics.ProtectionsApplied.ShouldBe(0);

        if (CanSafelyExecuteAntiDebugInProcess())
        {
            Invoke(context.Compilation!, "ProtectedOps", "Calculate", 4, 5).ShouldBe(17);
            Invoke(context.Compilation!, "ProtectedOps", "Uninstrumented", 9).ShouldBe(10);
        }
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task SourceAntiDebug_CompilesUnderCSharp73WithZeroWarnings_AndExecutesCleanly(RuntimeProfile profile)
    {
        const string source = """
            namespace LegacyProtected
            {
                public static class Worker
                {
                    public static string Greet(string name)
                    {
                        return "Hello, " + name;
                    }
                }
            }
            """;

        var compilation = CreateCleanCompilation(source, LanguageVersion.CSharp7_3);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            RuntimeProfile = profile,
            Protection = { AntiDebug = true }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceAntiDebug(NullLogger<SourceAntiDebug>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(1);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        if (CanSafelyExecuteAntiDebugInProcess())
        {
            Invoke(context.Compilation!, "Worker", "Greet", "Ada").ShouldBe("Hello, Ada");
        }
    }

    #endregion

    #region SourceControlFlowObfuscator

    [Theory]
    [InlineData(ControlFlowMode.Switch)]
    [InlineData(ControlFlowMode.Combined)]
    public async Task SourceControlFlowObfuscator_HoistsLocals_ShufflesSwitchCases_UsesXorDeltaTransitions_AndExecutesIdentically(
        ControlFlowMode mode)
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;

            public class OrderCalculator
            {
                public string FormatInvoice(string customer, int qty, decimal unitPrice, string? note)
                {
                    int discountPct = qty >= 10 ? 15 : 5;
                    var subtotal = qty * unitPrice;
                    string? sanitizedNote = note == null ? null : note.Trim();
                    int a = 2, b = 3;
                    int uninit;
                    uninit = a + b;
                    var label = $"{customer}:{subtotal:0.00}:d{discountPct}:{uninit}";
                    return sanitizedNote == null ? label : $"{label} ({sanitizedNote})";
                }

                public T TagValue<T>(T item, string prefix)
                {
                    var items = new List<T>();
                    items.Add(item);
                    var countText = prefix + ":" + items.Count;
                    if (countText.Length == 0)
                        throw new InvalidOperationException();
                    return items[0];
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = mode, Intensity = 100 }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(2);
        context.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var root = await context.Compilation!.SyntaxTrees.First().GetRootAsync();
        var formatMethod = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "FormatInvoice");
        var methodText = formatMethod.ToFullString();

        // Real-world method with int/var/string locals must be switch-flattened (not skipped).
        var switchStmt = formatMethod.DescendantNodes().OfType<SwitchStatementSyntax>().Single();
        methodText.ShouldContain("while (");
        methodText.ShouldContain("^=");

        // Verify case labels are genuinely shuffled relative to the XOR-delta execution chain.
        var caseValuesInSourceOrder = new List<int>();
        var nextStateByCase = new Dictionary<int, int>();
        foreach (var section in switchStmt.Sections)
        {
            var caseLabel = section.Labels.OfType<CaseSwitchLabelSyntax>().FirstOrDefault();
            if (caseLabel is null)
                continue;

            var caseState = int.Parse(caseLabel.Value.ToString(), System.Globalization.CultureInfo.InvariantCulture);
            caseValuesInSourceOrder.Add(caseState);

            var xorAssign = section.Statements
                .SelectMany(s => s.DescendantNodesAndSelf())
                .OfType<AssignmentExpressionSyntax>()
                .FirstOrDefault(a => a.IsKind(SyntaxKind.ExclusiveOrAssignmentExpression));
            if (xorAssign != null)
            {
                var delta = int.Parse(xorAssign.Right.ToString(), System.Globalization.CultureInfo.InvariantCulture);
                nextStateByCase[caseState] = unchecked(caseState ^ delta);
            }
        }

        caseValuesInSourceOrder.Count.ShouldBeGreaterThanOrEqualTo(5);

        // Extract initial state from `int __state_... = <init>;` before the while loop.
        var stateInitMatch = Regex.Match(methodText, @"int\s+__state_\d+\s*=\s*(\d+)\s*;");
        stateInitMatch.Success.ShouldBeTrue();
        var initialState = int.Parse(stateInitMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

        var executionOrder = new List<int>();
        var cursor = initialState;
        while (cursor >= 0 && executionOrder.Count <= caseValuesInSourceOrder.Count)
        {
            executionOrder.Add(cursor);
            if (!nextStateByCase.TryGetValue(cursor, out cursor))
                break;
        }

        executionOrder.Count.ShouldBe(caseValuesInSourceOrder.Count);
        caseValuesInSourceOrder.ShouldNotBe(executionOrder, "switch cases must be shuffled, not sequential");

        // Verify exact runtime execution parity.
        var obf = context.Compilation!;
        Invoke(obf, "OrderCalculator", "FormatInvoice", "Ada", 10, 2.5m, " vip ")
            .ShouldBe("Ada:25.00:d15:5 (vip)");
        Invoke(obf, "OrderCalculator", "FormatInvoice", "Ada", 2, 3.0m, null)
            .ShouldBe("Ada:6.00:d5:5");

        var tagResult = InvokeGeneric(obf, "OrderCalculator", "TagValue", [typeof(int)], 42, "ok");
        tagResult.ShouldBe(42);
    }

    [Theory]
    [InlineData(LanguageVersion.CSharp7_3)]
    [InlineData(LanguageVersion.Latest)]
    public async Task SourceControlFlowObfuscator_CompilesWithZeroWarnings_UnderCSharp73AndNullableDisabled(
        LanguageVersion languageVersion)
    {
        const string source = """
            public class LegacyFlow
            {
                public string Join(string a, int count)
                {
                    int doubled = count * 2;
                    string tag = "n:" + doubled;
                    var combined = a + "-" + tag;
                    return combined;
                }
            }
            """;

        var parseOptions = new CSharpParseOptions(languageVersion);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions, "legacy.cs");
        var compilation = CSharpCompilation.Create(
            "Wave3CfLegacy",
            [tree],
            FullReferences.Value,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Disable));

        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Combined, Intensity = 100 }
        });
        var result = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);
        ShouldCompileWithZeroWarnings(context.Compilation!);
        Invoke(context.Compilation!, "LegacyFlow", "Join", "item", 4).ShouldBe("item-n:8");
    }

    [Theory]
    [InlineData(ControlFlowMode.Switch)]
    [InlineData(ControlFlowMode.Combined)]
    public async Task SourceControlFlowObfuscator_NullableEnable_PreservesReassignedVarNullabilityAndGuardedNullableFlowWithZeroWarnings(
        ControlFlowMode mode)
    {
        const string source = """
            #nullable enable
            public class NullableSafety
            {
                public string? MaybeClear(bool clear)
                {
                    var s = "initial";
                    if (clear)
                        s = null;
                    return s;
                }

                public int Measure(string? input)
                {
                    if (input == null)
                        return 0;
                    int len = input.Length;
                    return len + 1;
                }

                public int MeasureLocal(string? raw)
                {
                    string? trimmed = raw?.Trim();
                    if (trimmed == null)
                        return 0;
                    int len = trimmed.Length;
                    return len + 2;
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = mode, Intensity = 100 }
        });
        var result = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(3);
        context.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        // MaybeClear must still be switch-flattened cleanly without CS8600.
        var root = await context.Compilation!.SyntaxTrees.First().GetRootAsync();
        var maybeClear = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "MaybeClear");
        maybeClear.DescendantNodes().OfType<SwitchStatementSyntax>().Count().ShouldBe(1);

        var obf = context.Compilation!;
        Invoke(obf, "NullableSafety", "MaybeClear", false).ShouldBe("initial");
        Invoke(obf, "NullableSafety", "MaybeClear", true).ShouldBeNull();
        Invoke(obf, "NullableSafety", "Measure", new object?[] { null }).ShouldBe(0);
        Invoke(obf, "NullableSafety", "Measure", "hello").ShouldBe(6);
        Invoke(obf, "NullableSafety", "MeasureLocal", new object?[] { null }).ShouldBe(0);
        Invoke(obf, "NullableSafety", "MeasureLocal", "  abc ").ShouldBe(5);
    }

    private static object? InvokeGeneric(
        Compilation compilation,
        string typeName,
        string methodName,
        Type[] typeArguments,
        params object?[] args)
    {
        using var ms = new MemoryStream();
        var emit = RoundTrip(compilation).Emit(ms);
        emit.Success.ShouldBeTrue(ErrorText(emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        ms.Position = 0;
        var alc = new System.Runtime.Loader.AssemblyLoadContext($"w3-gen-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(ms);
            var type = asm.GetTypes().First(t => t.Name == typeName);
            var method = type.GetMethod(methodName)!.MakeGenericMethod(typeArguments);
            var instance = Activator.CreateInstance(type);
            return method.Invoke(instance, args);
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region SourceStringEncryptor

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task SourceStringEncryptor_UsesMaskedKeyInitializer_AndExecutesIdenticallyUnderCSharp73(
        EncryptionAlgorithm algorithm)
    {
        const string source = """
            namespace LegacyStrings
            {
                public static class Greeter
                {
                    public static string Message(string user)
                    {
                        string prefix = "Welcome back, ";
                        string suffix = " [verified-session]";
                        return prefix + user + suffix;
                    }

                    public static string Unicode() => "Unicode-Ω-🚀-end";
                }
            }
            """;

        var compilation = CreateCleanCompilation(source, LanguageVersion.CSharp7_3);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            StringEncryption =
            {
                Enabled = true,
                Algorithm = algorithm,
                MinStringLength = 3
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.StringsEncrypted.ShouldBe(3);
        context.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldNotContain("Welcome back, ");
        output.ShouldNotContain("[verified-session]");
        output.ShouldNotContain("Unicode-Ω-🚀-end");
        output.ShouldContain("private static readonly byte[] _key = InitKey();");
        output.ShouldContain("private static byte[] InitKey()");

        // Verify InitKey() reconstructs the key via masked byte arithmetic with no plaintext FromBase64String key literal.
        var initKeyMatch = Regex.Match(output, @"private static byte\[\] InitKey\(\)[\s\S]*?return k;\s*\}");
        initKeyMatch.Success.ShouldBeTrue();
        initKeyMatch.Value.ShouldNotContain("FromBase64String");
        initKeyMatch.Value.ShouldContain("unchecked((byte)");

        var keyFieldDecl = Regex.Match(output, @"private static readonly byte\[\] _key = [^;]+;");
        keyFieldDecl.Success.ShouldBeTrue();
        keyFieldDecl.Value.ShouldNotContain("FromBase64String");

        var obf = context.Compilation!;
        Invoke(obf, "Greeter", "Message", "Ada").ShouldBe("Welcome back, Ada [verified-session]");
        Invoke(obf, "Greeter", "Unicode").ShouldBe("Unicode-Ω-🚀-end");
    }

    #endregion

    #region End-to-End 6-Obfuscator Source Pipeline

    [Fact]
    public async Task SourcePipeline_AllSixSourceObfuscatorsTogether_SingleFileAndMultiFile_ExecuteIdentically()
    {
        var dir = NewTempDirectory();
        try
        {
            const string singleSource = """
                #nullable enable
                using System;

                namespace ParityApp;

                /// <summary>Service docs to strip.</summary>
                public static class InvoiceEngine
                {
                    // Helper comment
                    public static string Summarize(string name, int count)
                    {
                        int baseFee = 2500;
                        var label = "Invoice";
                        int/*c*/total = baseFee + (count * 125);
                        return $"{label}:{name}:{total}";
                    }
                }
                """;

            var singleInput = Path.Combine(dir, "Single.cs");
            var singleOutput = Path.Combine(dir, "Single.obfuscated.cs");
            await File.WriteAllTextAsync(singleInput, singleSource);

            var multiDir = Path.Combine(dir, "multi");
            var multiOut = Path.Combine(dir, "multi-out");
            Directory.CreateDirectory(multiDir);
            var fileA = Path.Combine(multiDir, "MathHelpers.cs");
            var fileB = Path.Combine(multiDir, "Runner.cs");
            await File.WriteAllTextAsync(fileA, """
                namespace MultiApp
                {
                    internal static class InternalMath
                    {
                        /// <summary>Secret multiplier.</summary>
                        internal static int Scale(int x)
                        {
                            int factor = 37;
                            int bias = 91;
                            return (x * factor) + bias;
                        }
                    }
                }
                """);
            await File.WriteAllTextAsync(fileB, """
                namespace MultiApp
                {
                    public static class Runner
                    {
                        public static string Execute(int value, string tag)
                        {
                            var scaled = InternalMath.Scale(value);
                            var label = "ResultTag";
                            return $"{label}:{tag}:{scaled}";
                        }
                    }
                }
                """);

            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                RuntimeProfile = RuntimeProfile.NativeAot,
                StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256, MinStringLength = 3 },
                ConstantEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor, IntegerThreshold = 2 },
                Protection = { AntiDebug = true },
                ControlFlow = { Enabled = true, Mode = ControlFlowMode.Combined, Intensity = 100 },
                SymbolRenaming = { Enabled = true, PreservePublicApi = true, Mode = NamingMode.Sequential },
                Metadata = { RemoveDebugInfo = true, StripDocumentation = true }
            };

            await using var container = BuildContainer();
            var service = container.Resolve<IObfuscationService>();

            // Single-file run
            var singleRes = await service.ObfuscateAsync(singleInput, singleOutput, settings);
            singleRes.Success.ShouldBeTrue(singleRes.ErrorMessage);
            singleRes.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
            singleRes.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(0);
            singleRes.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);
            singleRes.Statistics.MethodsControlFlowObfuscated.ShouldBeGreaterThan(0);
            singleRes.Statistics.MetadataItemsRemoved.ShouldBeGreaterThan(0);

            var singleOutText = await File.ReadAllTextAsync(singleOutput);
            singleOutText.ShouldNotContain("Service docs to strip");
            singleOutText.ShouldNotContain("Helper comment");
            singleOutText.ShouldNotContain("2500");
            singleOutText.ShouldNotContain("\"Invoice\"");
            singleOutText.ShouldNotContain("kernel32");

            var singleCompilation = CreateCleanCompilation(singleOutText);
            ShouldCompileWithZeroWarnings(singleCompilation);
            if (CanSafelyExecuteAntiDebugInProcess())
            {
                Invoke(singleCompilation, "InvoiceEngine", "Summarize", "Acme", 4)
                    .ShouldBe($"Invoice:Acme:{2500 + 4 * 125}");
            }

            // Multi-file run
            var multiRes = await service.ObfuscateSourcesAsync([fileA, fileB], multiOut, settings);
            multiRes.Success.ShouldBeTrue(multiRes.ErrorMessage);
            multiRes.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
            multiRes.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(0);
            multiRes.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);
            multiRes.Statistics.MethodsControlFlowObfuscated.ShouldBeGreaterThan(0);
            multiRes.Statistics.TypesRenamed.ShouldBeGreaterThan(0);
            multiRes.Statistics.MetadataItemsRemoved.ShouldBeGreaterThan(0);

            var outFiles = Directory.GetFiles(multiOut, "*.cs", SearchOption.AllDirectories)
                .Select(p => (Path: p, Source: File.ReadAllText(p)))
                .ToArray();
            var multiCompilation = CreateCleanCompilation(outFiles);
            ShouldCompileWithZeroWarnings(multiCompilation);
            if (CanSafelyExecuteAntiDebugInProcess())
            {
                Invoke(multiCompilation, "Runner", "Execute", 10, "live")
                    .ShouldBe($"ResultTag:live:{10 * 37 + 91}");
            }
        }
        finally
        {
            DeleteQuietly(dir);
        }
    }

    #endregion
}
