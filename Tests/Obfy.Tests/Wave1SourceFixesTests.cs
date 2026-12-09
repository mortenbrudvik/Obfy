using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Source;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Shouldly;
using static Obfy.Tests.SourceRvTestSupport;

namespace Obfy.Tests;

/// <summary>
/// Regression tests for Wave 1C fixes in <see cref="SourceSymbolRenamer"/>,
/// <see cref="SourceStringEncryptor"/>, and <see cref="SourceControlFlowObfuscator"/>
/// (OBF-013, OBF-014).
/// </summary>
public class Wave1SourceFixesTests
{
    private static void ShouldCompileWithZeroWarnings(Compilation compilation)
    {
        var roundTripped = RoundTrip(compilation);
        var diagnostics = roundTripped.GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToList();
        diagnostics.ShouldBeEmpty(ErrorText(diagnostics));
    }

    private static CSharpCompilation CreateCleanCompilation(
        string source,
        LanguageVersion languageVersion = LanguageVersion.Latest,
        bool checkOverflow = false)
    {
        return CreateCleanCompilation([("input.cs", source)], languageVersion, checkOverflow);
    }

    private static CSharpCompilation CreateCleanCompilation(
        (string Path, string Source)[] files,
        LanguageVersion languageVersion = LanguageVersion.Latest,
        bool checkOverflow = false)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();

        var parseOptions = new CSharpParseOptions(languageVersion);
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, parseOptions, f.Path))
            .ToList();

        var nullableMode = languageVersion >= LanguageVersion.CSharp8
            ? NullableContextOptions.Enable
            : NullableContextOptions.Disable;

        return CSharpCompilation.Create(
            "Wave1CTestAssembly",
            trees,
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                checkOverflow: checkOverflow,
                nullableContextOptions: nullableMode));
    }

    private static object? InvokeRenamed(PipelineContext context, string originalType, string originalMethod, params object?[] args)
    {
        var map = context.SymbolMap;
        var newType = map.TryGetValue($"NamedType:{originalType}", out var mappedType)
            ? mappedType
            : originalType.Split('.').Last();
        var methodPrefix = $"Method:{originalType}.{originalMethod}(";
        var newMethod = map.FirstOrDefault(p => p.Key.StartsWith(methodPrefix, StringComparison.Ordinal)).Value
            ?? originalMethod;
        return Invoke(context.Compilation!, newType, newMethod, args);
    }

    // ---- OBF-013: SourceSymbolRenamer -----------------------------------------------------------------------------

    [Fact]
    public async Task SourceSymbolRenamer_UnreadableMode_MultiMemberClass_HasZeroCfCollisionsAndCompilesCleanly()
    {
        var fields = string.Join("\n", Enumerable.Range(0, 80).Select(i => $"    private int _field{i} = {i};"));
        var methods = string.Join("\n", Enumerable.Range(0, 80).Select(i => $"    private int Method{i}(int arg{i}) {{ int local{i} = arg{i} + _field{i}; return local{i}; }}"));
        var props = string.Join("\n", Enumerable.Range(0, 40).Select(i => $"    private int Prop{i} {{ get; set; }}"));
        var sumCalls = string.Join(" + ", Enumerable.Range(0, 80).Select(i => $"Method{i}(1)"));

        var source = $$"""
            namespace StressTest
            {
                public class BigClass
                {
            {{fields}}
            {{props}}
            {{methods}}
                    public int RunAll() => {{sumCalls}};
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Unreadable,
                PreservePublicApi = true
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Warnings.ShouldBeEmpty();
        ShouldCompileWithZeroWarnings(context.Compilation!);

        // Verify zero Unicode Cf formatting characters were emitted in renamed symbols.
        foreach (var newName in context.SymbolMap.Values)
        {
            newName.Any(ch => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format)
                .ShouldBeFalse($"generated identifier '{newName}' contained a Unicode Cf format character");
        }

        var expected = Enumerable.Range(0, 80).Sum(i => i + 1);
        Invoke(context.Compilation!, "BigClass", "RunAll").ShouldBe(expected);
    }

    [Fact]
    public async Task SourceSymbolRenamer_PreservePublicApi_RenamesLocalsAndLambdaParamsInPublicMethods()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;

            public class PublicService
            {
                public int Compute(int publicParam, object rawInput)
                {
                    int secretLocal = publicParam * 2;
                    for (int loopIndex = 0; loopIndex < 2; loopIndex++)
                    {
                        secretLocal += loopIndex;
                    }

                    foreach (var eachItem in new[] { 1, 2 })
                    {
                        secretLocal += eachItem;
                    }

                    using (var streamLocal = new MemoryStream())
                    {
                        secretLocal += (int)streamLocal.Length;
                    }

                    try
                    {
                        if (int.TryParse("5", out var parsedOut))
                        {
                            secretLocal += parsedOut;
                        }
                    }
                    catch (InvalidOperationException caughtEx)
                    {
                        secretLocal += caughtEx.Message.Length;
                    }

                    if (rawInput is string patternText)
                    {
                        secretLocal += patternText.Length;
                    }

                    Func<int, int> typedLambda = (int lambdaParam) => lambdaParam + 3;
                    Func<int, int> simpleLambda = simpleParam => simpleParam + 1;
                    int LocalHelper(int localArg) => localArg + 4;

                    var queryTotal = (from rangeItem in new[] { 2, 3 } select rangeItem * 2).Sum();
                    return secretLocal + typedLambda(1) + simpleLambda(2) + LocalHelper(3) + queryTotal;
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreservePublicApi = true,
                Mode = NamingMode.Sequential
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("public class PublicService");
        output.ShouldContain("public int Compute(int publicParam, object rawInput)");

        foreach (var renamedLocal in new[]
        {
            "secretLocal", "loopIndex", "eachItem", "streamLocal", "parsedOut",
            "caughtEx", "patternText", "lambdaParam", "simpleParam",
            "LocalHelper", "localArg", "rangeItem", "queryTotal"
        })
        {
            output.ShouldNotContain(renamedLocal);
        }

        result.Statistics.ParametersRenamed.ShouldBeGreaterThan(0);
        result.Statistics.MethodsRenamed.ShouldBe(1); // LocalHelper

        // Compute(10, "hi"):
        // secretLocal: 20 + (0+1) + (1+2) + 0 + 5 + 2 = 31
        // typedLambda(1)=4, simpleLambda(2)=3, LocalHelper(3)=7, queryTotal=4+6=10 => 55
        Invoke(context.Compilation!, "PublicService", "Compute", 10, "hi").ShouldBe(55);
    }

    [Fact]
    public async Task SourceSymbolRenamer_RenameNamespaces_RenamesInternalNamespacesAcrossFilesAndPreservesPublicAndSystem()
    {
        var files = new[]
        {
            ("InternalTypes.cs", """
                namespace Company.Internal.Core
                {
                    internal class SecretWorker
                    {
                        internal static int GetValue() => 21;
                    }
                }
                """),
            ("Consumer.cs", """
                namespace Company.PublicApi;

                using Company.Internal.Core;
                using System;

                public static class PublicEntry
                {
                    public static int Run()
                    {
                        var direct = Company.Internal.Core.SecretWorker.GetValue();
                        var imported = SecretWorker.GetValue();
                        return direct + imported + Math.Abs(0);
                    }
                }
                """)
        };

        var compilation = CreateCleanCompilation(files);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreservePublicApi = true,
                RenameNamespaces = true,
                Mode = NamingMode.Sequential
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var combined = SourceOf(context);
        // Company has public Company.PublicApi underneath, so Company and PublicApi stay intact.
        combined.ShouldContain("namespace Company.PublicApi;");
        combined.ShouldContain("using System;");
        // Internal child namespaces Company.Internal and Company.Internal.Core contain no public/excluded types.
        combined.ShouldNotContain("Company.Internal");
        combined.ShouldNotContain("SecretWorker");

        result.Statistics.NamespacesRenamed.ShouldBe(2); // Company.Internal and Company.Internal.Core
        context.SymbolMap.Keys.ShouldContain("Namespace:Company.Internal");
        context.SymbolMap.Keys.ShouldContain("Namespace:Company.Internal.Core");
        context.SymbolMap.Keys.ShouldNotContain("Namespace:Company");
        context.SymbolMap.Keys.ShouldNotContain("Namespace:Company.PublicApi");

        Invoke(context.Compilation!, "PublicEntry", "Run").ShouldBe(42);
    }

    [Fact]
    public async Task SourceSymbolRenamer_RenameNamespaces_DoesNotRenameSystemPolyfillNamespace()
    {
        const string source = """
            namespace System.CustomPolyfill
            {
                internal static class Helper
                {
                    internal static int Ping() => 7;
                }
            }

            namespace MyApp
            {
                internal static class Runner
                {
                    internal static int Go() => System.CustomPolyfill.Helper.Ping();
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreservePublicApi = false,
                RenameNamespaces = true,
                Mode = NamingMode.Sequential
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("namespace System.");
        output.ShouldNotContain("CustomPolyfill");
        output.ShouldNotContain("MyApp");
        InvokeRenamed(context, "MyApp.Runner", "Go").ShouldBe(7);
    }

    [Fact]
    public async Task SourceSymbolRenamer_RenamesDelegatesTypeParametersLocalFunctionsAndIndirectInterfaceBasePreserved()
    {
        const string source = """
            using System;

            public interface IContract
            {
                int Compute();
                string Tag { get; }
            }

            internal delegate TOut MapperDelegate<TIn, TOut>(TIn sourceValue);

            internal class ContractBase
            {
                public int Compute() => 30;
                public string Tag => "ok";
            }

            internal class ContractDerived : ContractBase, IContract
            {
            }

            internal partial class GenericWorker<TItem> where TItem : notnull
            {
                private readonly TItem _item;
                public GenericWorker(TItem item) => _item = item;

                partial void Transform<TArg>(TArg input, ref int acc);

                public string Execute(MapperDelegate<int, int> mapper)
                {
                    int acc = 0;
                    Transform(12, ref acc);
                    IContract contract = new ContractDerived();
                    return $"{_item}:{mapper(acc + contract.Compute())}:{contract.Tag}";
                }
            }

            internal partial class GenericWorker<TItem>
            {
                partial void Transform<TArg>(TArg input, ref int acc)
                {
                    acc += Convert.ToInt32(input);
                }
            }

            public static class Entry
            {
                public static string Run()
                {
                    MapperDelegate<int, int> doubler = x => x * 2;
                    var worker = new GenericWorker<string>("W");
                    return worker.Execute(doubler);
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreservePublicApi = false,
                Mode = NamingMode.Sequential
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldNotContain("MapperDelegate");
        output.ShouldNotContain("TIn");
        output.ShouldNotContain("TOut");
        output.ShouldNotContain("sourceValue");
        output.ShouldNotContain("TItem");
        output.ShouldNotContain("TArg");
        // Base-class indirect interface satisfaction must keep Compute and Tag intact (no CS0535).
        output.ShouldContain("Compute");
        output.ShouldContain("Tag");

        InvokeRenamed(context, "Entry", "Run").ShouldBe("W:84:ok");
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public async Task SourceSymbolRenamer_RecordPositionalProperties_RequireBothRenamePropertiesAndRenameParameters(
        bool renameProperties,
        bool renameParameters,
        bool expectRenamed)
    {
        const string source = """
            internal record EntryRecord(string SecretTitle);

            public static class UseRecord
            {
                public static string Read()
                {
                    var positional = new EntryRecord("hello");
                    var named = new EntryRecord(SecretTitle: "world");
                    return $"{positional.SecretTitle}|{named.SecretTitle}";
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                RenameTypes = false,
                RenameMethods = false,
                RenameProperties = renameProperties,
                RenameParameters = renameParameters,
                RenameNamespaces = false,
                PreservePublicApi = false,
                Mode = NamingMode.Sequential
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        if (expectRenamed)
            output.ShouldNotContain("SecretTitle");
        else
            output.ShouldContain("SecretTitle");

        Invoke(context.Compilation!, "UseRecord", "Read").ShouldBe("hello|world");
    }

    [Fact]
    public async Task SourceSymbolRenamer_PreservesAnonymousObjectProjectionsAndInferredTupleNames()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;

            internal class ValueHolder
            {
                public int total { get; set; } = 15;
                public int count { get; set; } = 8;
            }

            public static class ProjectionCaller
            {
                public static int ReadLocalAnonymous(int seed)
                {
                    int total = seed + 5;
                    var obj = new { total };
                    return obj.total;
                }

                public static int ReadMemberAndConditionalAnonymous()
                {
                    var holder = new ValueHolder();
                    ValueHolder? maybe = holder;
                    var a = new { holder.total };
                    var b = new { maybe?.count };
                    return a.total + (b.count ?? 0);
                }

                public static int ReadRangeVariableAnonymous(IEnumerable<int> items)
                {
                    var projected = from x in items select new { x };
                    return projected.Sum(item => item.x);
                }

                public static int ReadTuplesAndSwapDeconstruction(int seed)
                {
                    int count = seed + 3;
                    var t = (count, 1);
                    var holder = new ValueHolder();
                    var m = (holder.count, 2);
                    int first = 10;
                    int second = 20;
                    (first, second) = (second, first);
                    var (p, q) = (first, second);
                    (int, int) unnamed = (count, 1);
                    (int x, int y)? nullableTuple = (count, 2);
                    var ternary = seed > 0 ? (count, 3) : (first, 4);
                    return t.count + t.Item2 + m.count + m.Item2 + p - q + unnamed.Item1 + nullableTuple.Value.x + ternary.Item1;
                }

                public static string RunAll()
                {
                    return $"{ReadLocalAnonymous(10)}|{ReadMemberAndConditionalAnonymous()}|{ReadRangeVariableAnonymous(new[] { 4, 5, 6 })}|{ReadTuplesAndSwapDeconstruction(7)}";
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            SymbolRenaming =
            {
                Enabled = true,
                PreservePublicApi = true,
                RenameTypes = true,
                RenameMethods = true,
                RenameProperties = true,
                RenameFields = true,
                RenameParameters = true,
                Mode = NamingMode.Sequential
            }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldNotContain("ValueHolder");
        output.ShouldContain("total =");
        output.ShouldContain("x =");
        output.ShouldContain("count:");

        // ReadLocalAnonymous(10) = 15
        // ReadMemberAndConditionalAnonymous() = 15 + 8 = 23
        // ReadRangeVariableAnonymous([4,5,6]) = 15
        // ReadTuplesAndSwapDeconstruction(7) = 10 + 1 + 8 + 2 + 20 - 10 + 10 + 10 + 10 = 61
        Invoke(context.Compilation!, "ProjectionCaller", "RunAll").ShouldBe("15|23|15|61");
    }

    // ---- OBF-014: SourceStringEncryptor ---------------------------------------------------------------------------

    [Fact]
    public async Task SourceStringEncryptor_SkipsExpressionTrees_WhileEncryptingRegularLambdasAndMethods()
    {
        const string source = """
            using System;
            using System.Linq;
            using System.Linq.Expressions;

            public class User
            {
                public string Name { get; set; } = "";
                public string[] Roles { get; set; } = Array.Empty<string>();
            }

            public static class QueryRunner
            {
                public static Expression<Func<User, bool>> BuildPredicate(string prefix)
                    => u => u.Name == "admin" || u.Name == $"role-{prefix}" || u.Roles.Any(r => r == "superuser");

                public static Func<User, bool> BuildDelegate()
                    => u => u.Name == "regular-secret";

                public static string Run()
                {
                    var expr = BuildPredicate("ops");
                    var bodyText = expr.ToString();
                    var compiled = expr.Compile();
                    var del = BuildDelegate();
                    return $"{bodyText.Contains("admin")}|{bodyText.Contains("superuser")}|{compiled(new User { Name = "admin" })}|{del(new User { Name = "regular-secret" })}";
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, StringSettings(minLength: 3));
        var result = await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance).ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("\"admin\"");
        output.ShouldContain("\"superuser\"");
        output.ShouldContain("role-");
        output.ShouldNotContain("\"regular-secret\"");

        Invoke(context.Compilation!, "QueryRunner", "Run").ShouldBe("True|True|True|True");
    }

    [Fact]
    public async Task SourceStringEncryptor_SkipsIQueryableQuerySyntax_WhileEncryptingIEnumerableQueries()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Linq;

            public static class LinqQueryRunner
            {
                public static List<string> QueryIQueryable(IQueryable<string> queryable, string tag)
                {
                    var q = from s in queryable
                            where s == "secret-filter" || s == $"secret-{tag}"
                            orderby s
                            select s;
                    return q.ToList();
                }

                public static List<string> QueryIEnumerable(IEnumerable<string> items)
                {
                    var q = from s in items
                            where s == "enumerable-secret"
                            select s;
                    return q.ToList();
                }

                public static string Run()
                {
                    var data = new[] { "secret-filter", "enumerable-secret", "other" };
                    var q = data.AsQueryable();
                    var qExprText = (from s in q where s == "secret-filter" select s).Expression.ToString();
                    var qHits = QueryIQueryable(q, "tag");
                    var eHits = QueryIEnumerable(data);
                    return $"{qExprText.Contains("secret-filter")}|{string.Join(",", qHits)}|{string.Join(",", eHits)}";
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, StringSettings(minLength: 3));
        var result = await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance).ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("\"secret-filter\"");
        output.ShouldContain("secret-{tag}");
        output.ShouldNotContain("\"enumerable-secret\"");

        Invoke(context.Compilation!, "LinqQueryRunner", "Run").ShouldBe("True|secret-filter|enumerable-secret");
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Aes256)]
    [InlineData(EncryptionAlgorithm.Xor)]
    public async Task SourceStringEncryptor_CachesDecryptedStringsAndCompilesOnCSharp73(EncryptionAlgorithm algorithm)
    {
        const string source = """
            public static class CacheTest
            {
                public static string GetSecret()
                {
                    return "cached-secret-value";
                }

                public static bool ReturnsSameCachedInstance()
                {
                    var first = GetSecret();
                    var second = GetSecret();
                    return object.ReferenceEquals(first, second);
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
        var result = await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance).ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldNotContain("using var ");
        output.ShouldContain("_cache");
        Invoke(context.Compilation!, "CacheTest", "GetSecret").ShouldBe("cached-secret-value");
        Invoke(context.Compilation!, "CacheTest", "ReturnsSameCachedInstance").ShouldBe(true);
    }

    [Fact]
    public async Task SourceStringEncryptor_EncryptsUtf8Literals_AndPreservesConstantAndExpressionContexts()
    {
        const string source = """
            using System;
            using System.Linq.Expressions;
            using System.Text;

            public static class Utf8Holder
            {
                public static string ReadSpan()
                {
                    ReadOnlySpan<byte> span = "utf8-span-secret"u8;
                    var inferred = "utf8-inferred-secret"u8;
                    return Encoding.UTF8.GetString(span) + "|" + Encoding.UTF8.GetString(inferred);
                }

                public static string ReadArray()
                {
                    byte[] bytes = "utf8-array-secret"u8.ToArray();
                    return Encoding.UTF8.GetString(bytes);
                }

                public static bool MatchCharSpanPattern(ReadOnlySpan<char> input)
                {
                    return input is "const-char-span";
                }

                public static string Run()
                {
                    Expression<Func<string, bool>> expr = s => s == "expr-literal";
                    return $"{ReadSpan()}|{ReadArray()}|{MatchCharSpanPattern("const-char-span")}|{expr.Compile()("expr-literal")}";
                }
            }
            """;

        var compilation = CreateCleanCompilation(source, LanguageVersion.CSharp11);
        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, StringSettings(minLength: 3));
        var result = await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance).ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldNotContain("utf8-span-secret");
        output.ShouldNotContain("utf8-inferred-secret");
        output.ShouldNotContain("utf8-array-secret");
        output.ShouldContain("\"const-char-span\"");
        output.ShouldContain("\"expr-literal\"");

        Invoke(context.Compilation!, "Utf8Holder", "Run")
            .ShouldBe("utf8-span-secret|utf8-inferred-secret|utf8-array-secret|True|True");
    }

    [Fact]
    public async Task SourceStringEncryptor_SkipsUtf8LiteralConcatenation_WhileEncryptingStandaloneUtf8Literals()
    {
        const string source = """
            using System;
            using System.Text;

            public static class Utf8ConcatHolder
            {
                public static string Run()
                {
                    ReadOnlySpan<byte> combined = "hello-"u8 + "world-secret"u8;
                    ReadOnlySpan<byte> parenthesized = ("left-"u8) + "right-secret"u8;
                    ReadOnlySpan<byte> standalone = "standalone-u8-secret"u8;
                    return $"{Encoding.UTF8.GetString(combined)}|{Encoding.UTF8.GetString(parenthesized)}|{Encoding.UTF8.GetString(standalone)}";
                }
            }
            """;

        var compilation = CreateCleanCompilation(source, LanguageVersion.CSharp11);
        ShouldCompileWithZeroWarnings(compilation);

        var context = PipelineContext.ForSourceCode(compilation, StringSettings(minLength: 3));
        var result = await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance).ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("\"hello-\"u8");
        output.ShouldContain("\"world-secret\"u8");
        output.ShouldContain("\"left-\"u8");
        output.ShouldContain("\"right-secret\"u8");
        output.ShouldNotContain("standalone-u8-secret");

        Invoke(context.Compilation!, "Utf8ConcatHolder", "Run")
            .ShouldBe("hello-world-secret|left-right-secret|standalone-u8-secret");
    }

    // ---- OBF-014: SourceControlFlowObfuscator ---------------------------------------------------------------------

    [Fact]
    public async Task SourceControlFlow_Switch_TerminalIfElseReturn_EmitsZeroCS0162Warnings()
    {
        const string source = """
            public class Branching
            {
                public int Counter;

                public int Choose(int x)
                {
                    Counter += x;
                    Counter *= 2;
                    if (Counter > 10)
                        return Counter + 1;
                    else
                        return Counter - 1;
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        Invoke(context.Compilation!, "Branching", "Choose", 10).ShouldBe(21);
        Invoke(context.Compilation!, "Branching", "Choose", 2).ShouldBe(3);
    }

    [Fact]
    public async Task SourceControlFlow_Switch_SemanticMethodNeedsReturnValue_HandlesAliasedAndCustomTaskLikeTypes()
    {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            using TaskAlias = System.Threading.Tasks.Task;

            public struct CustomTaskMethodBuilder
            {
                public static CustomTaskMethodBuilder Create() => default;
                public CustomTask Task => new CustomTask();
                public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine
                    => stateMachine.MoveNext();
                public void SetStateMachine(IAsyncStateMachine stateMachine) { }
                public void SetResult() { }
                public void SetException(Exception exception) => throw exception;
                public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
                    where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine { }
                public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
                    where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine { }
            }

            [AsyncMethodBuilder(typeof(CustomTaskMethodBuilder))]
            public struct CustomTask
            {
                public ValueTaskAwaiter GetAwaiter() => default;
            }

            public class AsyncHolder
            {
                public int Value;

                public async TaskAlias RunAliasedTaskAsync(int x)
                {
                    Value += x;
                    Value *= 2;
                    await Task.Yield();
                }

                public async global::System.Threading.Tasks.ValueTask RunGlobalValueTaskAsync(int x)
                {
                    Value += x;
                    Value += 3;
                    await Task.CompletedTask;
                }

                public async CustomTask RunCustomTaskAsync(int x)
                {
                    Value += x;
                    Value += 5;
                    await Task.CompletedTask;
                }

                public async Task<int> RunGenericTaskAsync(int x)
                {
                    Value += x;
                    await Task.CompletedTask;
                    return Value + 1;
                }

                public int RunSync()
                {
                    RunAliasedTaskAsync(4).GetAwaiter().GetResult();
                    RunGlobalValueTaskAsync(2).GetAwaiter().GetResult();
                    RunCustomTaskAsync(1).GetAwaiter().GetResult();
                    return RunGenericTaskAsync(3).GetAwaiter().GetResult();
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(5);
        ShouldCompileWithZeroWarnings(context.Compilation!);
        Invoke(context.Compilation!, "AsyncHolder", "RunSync").ShouldBe(23);
    }

    [Fact]
    public async Task SourceControlFlow_Switch_FallsBackToOpaquePredicates_WhenMethodCannotBeFlattened()
    {
        const string source = """
            using System;

            public class UnflattenableMethods
            {
                public int WithLocalsAndLoop(int n)
                {
                    int total = 0;
                    for (int i = 1; i <= n; i++)
                    {
                        total += i;
                    }
                    total += 10;
                    return total;
                }

                public int WithTryCatch(int x)
                {
                    int result = 0;
                    try
                    {
                        x = x + 2;
                        x = x * 3;
                        result = x;
                    }
                    catch (InvalidOperationException)
                    {
                        result = -1;
                    }
                    return result;
                }
            }
            """;

        var compilation = CreateCleanCompilation(source);
        ShouldCompileWithZeroWarnings(compilation);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForSourceCode(compilation, settings);
        var result = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(context);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(2);
        ShouldCompileWithZeroWarnings(context.Compilation!);

        var output = SourceOf(context);
        output.ShouldContain("InvalidOperationException");
        Invoke(context.Compilation!, "UnflattenableMethods", "WithLocalsAndLoop", 4).ShouldBe(20);
        Invoke(context.Compilation!, "UnflattenableMethods", "WithTryCatch", 5).ShouldBe(21);
    }

    [Fact]
    public async Task SourceControlFlow_OpaquePredicate_RotatesAllFourPredicateTemplatesAndAvoidsQuadraticIntensity()
    {
        var methodBlocks = string.Join("\n", Enumerable.Range(0, 60).Select(i => $$"""
                public int Calc{{i}}(int x)
                {
                    x = x + 1;
                    x = x + 2;
                    x = x + 3;
                    x = x + 4;
                    x = x + 5;
                    return x;
                }
            """));

        var source = $$"""
            public class PredicateGallery
            {
            {{methodBlocks}}
            }
            """;

        // Intensity 100 verifies all 4 predicate templates rotate cleanly under checked overflow.
        var fullContext = PipelineContext.ForSourceCode(
            CreateCleanCompilation(source, checkOverflow: true),
            new ObfySettings { ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 } });
        var fullResult = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(fullContext);

        fullResult.Success.ShouldBeTrue(fullResult.ErrorMessage);
        ShouldCompileWithZeroWarnings(fullContext.Compilation!);
        var fullOutput = SourceOf(fullContext);
        fullOutput.ShouldContain("global::System.Environment.TickCount");
        fullOutput.ShouldContain("global::System.Environment.ProcessorCount");
        fullOutput.ShouldContain("global::System.Environment.CurrentManagedThreadId");
        fullOutput.ShouldContain("global::System.GC.MaxGeneration");
        Invoke(fullContext.Compilation!, "PredicateGallery", "Calc0", 10).ShouldBe(25);

        // Intensity 50 in OpaquePredicate mode must not square intensity (50%*50% = 25%):
        // across 60 6-statement methods (360 sites), non-quadratic wrapping produces ~50% (~180),
        // well above 130 (whereas quadratic 25% averages ~90 + small min-1 floor).
        var halfContext = PipelineContext.ForSourceCode(
            CreateCleanCompilation(source),
            new ObfySettings { ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 50 } });
        var halfResult = await new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance)
            .ObfuscateAsync(halfContext);

        halfResult.Success.ShouldBeTrue(halfResult.ErrorMessage);
        halfResult.Statistics.MethodsControlFlowObfuscated.ShouldBe(60);
        var wrappedCount = SourceOf(halfContext).Split("InvalidOperationException").Length - 1;
        wrappedCount.ShouldBeGreaterThan(135);
    }
}
