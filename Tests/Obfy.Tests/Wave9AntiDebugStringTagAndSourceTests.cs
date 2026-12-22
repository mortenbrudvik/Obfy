using System.Diagnostics;
using System.Reflection;
using System.Resources;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Obfuscators.Source;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;
using FieldAttributes = dnlib.DotNet.FieldAttributes;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Obfy.Tests;

public class Wave9AntiDebugStringTagAndSourceTests : IDisposable
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> FullReferences = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave9");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region Helpers

    private static ModuleDefUser CreateModule(string name = "Wave9Test")
    {
        var module = new ModuleDefUser(name, Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var assembly = new AssemblyDefUser(name, new Version(1, 0, 0, 0));
        assembly.Modules.Add(module);
        return module;
    }

    private string CompileAssembly(
        string source,
        string assemblyName,
        OutputKind kind = OutputKind.DynamicallyLinkedLibrary,
        OptimizationLevel optimizationLevel = OptimizationLevel.Release,
        params ResourceDescription[] resources)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            FullReferences.Value,
            new CSharpCompilationOptions(
                kind,
                optimizationLevel: optimizationLevel,
                nullableContextOptions: NullableContextOptions.Enable));

        var ext = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
        var path = Path.Combine(_dir, assemblyName + ext);
        using var fs = File.Create(path);
        var emit = compilation.Emit(fs, manifestResources: resources);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static byte[] BuildResources(params (string Key, object Value)[] entries)
    {
        using var ms = new MemoryStream();
        using (var writer = new ResourceWriter(ms))
        {
            foreach (var (key, value) in entries)
                writer.AddResource(key, value);
            writer.Generate();
        }

        return ms.ToArray();
    }

    private static Dictionary<string, string> ReadResourceStrings(EmbeddedResource resource)
    {
        using var input = new MemoryStream(resource.CreateReader().ToArray());
        using var reader = new ResourceReader(input);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var enumerator = reader.GetEnumerator();
        while (enumerator.MoveNext())
            values[enumerator.Key.ToString()!] = (string)enumerator.Value!;
        return values;
    }

    private static bool CallsAntiDebugCheck(MethodDef method)
    {
        if (!method.HasBody)
            return false;

        foreach (var instr in method.Body.Instructions)
        {
            if (instr.OpCode != OpCodes.Call)
                continue;

            if (instr.Operand is IMethod called &&
                called.Name.String == "Check" &&
                called.DeclaringType != null &&
                called.DeclaringType.Name.String == "<AntiDebug>")
            {
                return true;
            }
        }

        return false;
    }

    private static MethodDef CreateSyntheticMethod(
        TypeDef owner,
        string name,
        int instructionCount,
        MethodAttributes attributes = MethodAttributes.Public | MethodAttributes.Static)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(instructionCount, 2);

        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(owner.Module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            attributes);
        var body = new CilBody();
        for (var i = 0; i < instructionCount - 2; i++)
            body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        owner.Methods.Add(method);
        return method;
    }

    private static string ExpectedHexSuffix(string assemblyName) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(assemblyName)).AsSpan(0, 4));

    private static CSharpCompilation RoundTripCompilation(
        Compilation compilation,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool treatWarningsAndCs0436AsErrors = false)
    {
        var trees = compilation.SyntaxTrees
            .Select(t => (SyntaxTree)CSharpSyntaxTree.ParseText(
                t.GetRoot().ToFullString(),
                t.Options as CSharpParseOptions,
                t.FilePath))
            .ToList();

        var options = new CSharpCompilationOptions(
            outputKind,
            nullableContextOptions: NullableContextOptions.Enable);
        if (treatWarningsAndCs0436AsErrors)
        {
            options = options
                .WithGeneralDiagnosticOption(ReportDiagnostic.Error)
                .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>(StringComparer.Ordinal)
                {
                    ["CS0436"] = ReportDiagnostic.Error
                });
        }

        return CSharpCompilation.Create(
            compilation.AssemblyName,
            trees,
            compilation.References,
            options);
    }

    private static bool CanSafelyExecuteAntiDebugInProcess() =>
        !Debugger.IsAttached &&
        !Debugger.IsLogging() &&
        Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") != "1" &&
        Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") != "1" &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS"));

    #endregion

    #region OBF-002: Targeted AntiDebug Method Injection

    [Fact]
    public async Task AntiDebug_TargetedInjection_InstrumentsMainAndComplexMethods_WhileSkippingTinyGettersAndLeaves()
    {
        const string source = """
            public class Widget
            {
                public int ValueA { get; }
                public int ValueB { get; set; }
                public string Label => "L";

                public Widget(int a, int b)
                {
                    ValueA = a;
                    ValueB = b;
                }

                public static int LeafConstant() => 42;
                public static int LeafPassThrough(int x) => x + 1;

                public static int ComplexBranching(int x, int y)
                {
                    int acc = 0;
                    if (x > 0)
                        acc += x * 3;
                    else
                        acc -= y * 2;
                    return acc + (x ^ y);
                }

                public static int ComplexLoop(int limit)
                {
                    int total = 0;
                    for (int i = 0; i < limit; i++)
                        total += (i * 2) + 1;
                    return total;
                }

                public static void Main()
                {
                }
            }
            """;

        var input = CompileAssembly(source, "TargetedAntiDebugApp", OutputKind.ConsoleApplication, OptimizationLevel.Release);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var widget = module.Types.Single(t => t.Name == "Widget");
        var main = module.EntryPoint;
        main.ShouldNotBeNull();
        main!.Body.Instructions.Count.ShouldBeLessThan(4);

        var complexBranching = widget.FindMethod("ComplexBranching")!;
        var complexLoop = widget.FindMethod("ComplexLoop")!;
        var getA = widget.FindMethod("get_ValueA")!;
        var getB = widget.FindMethod("get_ValueB")!;
        var setB = widget.FindMethod("set_ValueB")!;
        var getLabel = widget.FindMethod("get_Label")!;
        var leafConstant = widget.FindMethod("LeafConstant")!;
        var leafPassThrough = widget.FindMethod("LeafPassThrough")!;

        var settings = new ObfySettings { Protection = { AntiDebug = true } };
        var context = PipelineContext.ForAssembly(module, settings);
        var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance).ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var moduleCctor = module.GlobalType.FindStaticConstructor();
        moduleCctor.ShouldNotBeNull();
        CallsAntiDebugCheck(moduleCctor!).ShouldBeTrue("<Module>.cctor must call Check()");

        CallsAntiDebugCheck(main).ShouldBeTrue("EntryPoint Main must always be instrumented");
        CallsAntiDebugCheck(complexBranching).ShouldBeTrue("ComplexBranching must be instrumented");
        CallsAntiDebugCheck(complexLoop).ShouldBeTrue("ComplexLoop must be instrumented");

        CallsAntiDebugCheck(getA).ShouldBeFalse("Tiny getter get_ValueA should be skipped");
        CallsAntiDebugCheck(getB).ShouldBeFalse("Tiny getter get_ValueB should be skipped");
        CallsAntiDebugCheck(setB).ShouldBeFalse("Tiny setter set_ValueB should be skipped");
        CallsAntiDebugCheck(getLabel).ShouldBeFalse("Tiny getter get_Label should be skipped");
        CallsAntiDebugCheck(leafConstant).ShouldBeFalse("2-instruction leaf helper LeafConstant should be skipped");
        CallsAntiDebugCheck(leafPassThrough).ShouldBeFalse("Tiny leaf helper LeafPassThrough should be skipped");

        var output = Path.Combine(_dir, "TargetedAntiDebugApp.obf.exe");
        module.Write(output);

        if (CanSafelyExecuteAntiDebugInProcess())
        {
            var alc = new AssemblyLoadContext($"w9-ad-targeted-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(output);
                var t = asm.GetType("Widget")!;
                ((int)t.GetMethod("ComplexBranching")!.Invoke(null, [4, 2])!).ShouldBe(12 + (4 ^ 2));
                ((int)t.GetMethod("ComplexLoop")!.Invoke(null, [4])!).ShouldBe(16);
                ((int)t.GetMethod("LeafConstant")!.Invoke(null, null)!).ShouldBe(42);
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public async Task AntiDebug_MinimumCoverageFallback_InstrumentsBothMethodsInTinyLibrary()
    {
        const string source = """
            public static class TinyLib
            {
                public static int First() => 11;
                public static int Second() => 22;
            }
            """;

        var input = CompileAssembly(source, "TinyAntiDebugLib", OutputKind.DynamicallyLinkedLibrary, OptimizationLevel.Release);
        using var module = ModuleDefMD.Load(File.ReadAllBytes(input));

        var tinyLib = module.Types.Single(t => t.Name == "TinyLib");
        var first = tinyLib.FindMethod("First")!;
        var second = tinyLib.FindMethod("Second")!;
        first.Body.Instructions.Count.ShouldBeLessThan(8);
        second.Body.Instructions.Count.ShouldBeLessThan(8);

        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
        var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance).ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        CallsAntiDebugCheck(first).ShouldBeTrue("Minimum-coverage fallback must instrument First");
        CallsAntiDebugCheck(second).ShouldBeTrue("Minimum-coverage fallback must instrument Second");

        var moduleCctor = module.GlobalType.FindStaticConstructor();
        moduleCctor.ShouldNotBeNull();
        CallsAntiDebugCheck(moduleCctor!).ShouldBeTrue();

        var output = Path.Combine(_dir, "TinyAntiDebugLib.obf.dll");
        module.Write(output);

        if (CanSafelyExecuteAntiDebugInProcess())
        {
            var alc = new AssemblyLoadContext($"w9-ad-tiny-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(output);
                var t = asm.GetType("TinyLib")!;
                ((int)t.GetMethod("First")!.Invoke(null, null)!).ShouldBe(11);
                ((int)t.GetMethod("Second")!.Invoke(null, null)!).ShouldBe(22);
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public async Task AntiDebug_TypeCctorThresholdAndFallbackOrdering_AreDeterministic()
    {
        var module = CreateModule("CctorAndFallback");
        var type = new TypeDefUser("Ns", "Sample", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(type);

        // Non-global .cctor with 4 instructions qualifies directly.
        var typeCctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        typeCctor.Body = new CilBody
        {
            Instructions =
            {
                Instruction.Create(OpCodes.Nop),
                Instruction.Create(OpCodes.Nop),
                Instruction.Create(OpCodes.Nop),
                Instruction.Create(OpCodes.Ret)
            }
        };
        type.Methods.Add(typeCctor);

        // Large getter (>= 8 instructions) must still be skipped when primary coverage >= 2.
        var largeGetter = CreateSyntheticMethod(
            type,
            "get_BigProp",
            12,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName);
        largeGetter.SemanticsAttributes = dnlib.DotNet.MethodSemanticsAttributes.Getter;
        var prop = new PropertyDefUser("BigProp", new PropertySig(false, module.CorLibTypes.Int32))
        {
            GetMethod = largeGetter
        };
        type.Properties.Add(prop);

        var largeWork = CreateSyntheticMethod(type, "Work", 10);
        var tinyLeaf = CreateSyntheticMethod(type, "TinyLeaf", 2);

        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
        var result = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance).ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        CallsAntiDebugCheck(typeCctor).ShouldBeTrue("Type .cctor with >= 4 instructions qualifies");
        CallsAntiDebugCheck(largeWork).ShouldBeTrue("Method with >= 8 instructions qualifies");
        CallsAntiDebugCheck(largeGetter).ShouldBeFalse("Property getter is skipped once 2 user call sites exist");
        CallsAntiDebugCheck(tinyLeaf).ShouldBeFalse("2-instruction leaf is skipped once 2 user call sites exist");

        // Now verify fallback picks largest eligible tiny methods when 0 methods qualify primarily.
        var tinyModule = CreateModule("FallbackOrdering");
        var tinyType = new TypeDefUser("Ns", "TinyOnly", tinyModule.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        tinyModule.Types.Add(tinyType);

        var small2 = CreateSyntheticMethod(tinyType, "Small2", 2);
        var mid4 = CreateSyntheticMethod(tinyType, "Mid4", 4);
        var big6 = CreateSyntheticMethod(tinyType, "Big6", 6);

        var tinyContext = PipelineContext.ForAssembly(tinyModule, new ObfySettings { Protection = { AntiDebug = true } });
        var tinyResult = await new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance).ObfuscateAsync(tinyContext);
        tinyResult.Success.ShouldBeTrue(tinyResult.ErrorMessage);

        CallsAntiDebugCheck(big6).ShouldBeTrue("Fallback picks largest method first (6 instructions)");
        CallsAntiDebugCheck(mid4).ShouldBeTrue("Fallback picks second-largest method (4 instructions)");
        CallsAntiDebugCheck(small2).ShouldBeFalse("Smallest method (2 instructions) is left uninstrumented after reaching 2 call sites");
    }

    #endregion

    #region OBF-008: Per-Build Key-Derived ResourceCipherTag

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task StringEncryption_ControlAndLegacyTagResourceStrings_RoundTripAndPreserveGResources(
        EncryptionAlgorithm algorithm)
    {
        const string source = """
            using System.Resources;

            public static class ResSuite
            {
                public static string Get(string key) =>
                    new ResourceManager("Test.Strings", typeof(ResSuite).Assembly).GetString(key)!;
            }
            """;

        var regularResources = BuildResources(
            ("normal", "Normal"),
            ("sohHello", "\u0001hello"),
            ("sohBase64", "\u0001AAAA"),
            ("legacyFake", "\u0001\u0002\u000Efake"),
            ("legacyExact", "\u0001\u0002\u000E"));
        var gResources = BuildResources(("xamlLabel", "DoNotEncryptInGResources"));

        var input = CompileAssembly(
            source,
            $"ResTag_{algorithm}",
            OutputKind.DynamicallyLinkedLibrary,
            OptimizationLevel.Release,
            new ResourceDescription("Test.Strings.resources", () => new MemoryStream(regularResources), isPublic: true),
            new ResourceDescription("Test.g.resources", () => new MemoryStream(gResources), isPublic: true));
        var output = Path.Combine(_dir, $"ResTag_{algorithm}.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(input)))
        {
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption =
                {
                    Enabled = true,
                    Algorithm = algorithm,
                    EncryptConstantStrings = false,
                    EncryptResourceStrings = true,
                    MinStringLength = 3
                }
            };
            var context = PipelineContext.ForAssembly(module, settings);
            var result = await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Statistics.StringsEncrypted.ShouldBe(5);

            // *.g.resources must remain byte-for-byte untouched.
            var gRes = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "Test.g.resources");
            gRes.CreateReader().ToArray().ShouldBe(gResources);

            // All encrypted strings carry a 6-char sentinel tag ('\u0001' + 5 chars in U+E000..U+E0FF),
            // never the old fixed "\u0001\u0002\u000E" tag.
            var regRes = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "Test.Strings.resources");
            var encryptedMap = ReadResourceStrings(regRes);
            var tags = encryptedMap.Values.Select(v => v[..StringEncryptionObfuscator.ResourceCipherTagLength]).Distinct().ToList();
            tags.Count.ShouldBe(1);
            var tag = tags[0];
            tag.Length.ShouldBe(6);
            tag[0].ShouldBe('\u0001');
            for (var i = 1; i < tag.Length; i++)
                tag[i].ShouldBeInRange('\uE000', '\uE0FF');
            tag.StartsWith("\u0001\u0002\u000E", StringComparison.Ordinal).ShouldBeFalse();

            // <StringDecryptor>.Dr must contain no OpCodes.Ldstr instructions.
            var decryptor = module.Types.Single(t => t.Name == "<StringDecryptor>");
            var dr = decryptor.FindMethod("Dr");
            dr.ShouldNotBeNull();
            dr!.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr).ShouldBeFalse();

            module.Write(output);
        }

        var alc = new AssemblyLoadContext($"w9-res-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(output);
            var get = asm.GetType("ResSuite")!.GetMethod("Get")!;
            ((string)get.Invoke(null, ["normal"])!).ShouldBe("Normal");
            ((string)get.Invoke(null, ["sohHello"])!).ShouldBe("\u0001hello");
            ((string)get.Invoke(null, ["sohBase64"])!).ShouldBe("\u0001AAAA");
            ((string)get.Invoke(null, ["legacyFake"])!).ShouldBe("\u0001\u0002\u000Efake");
            ((string)get.Invoke(null, ["legacyExact"])!).ShouldBe("\u0001\u0002\u000E");
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task StringEncryption_TwoIndependentRuns_ProduceDifferentResourceCipherPrefixes_AndRemoveDeadConstant()
    {
        // Dead ResourceCipherPrefix constant must be removed.
        typeof(StringEncryptionObfuscator)
            .GetField("ResourceCipherPrefix", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .ShouldBeNull();

        const string source = """
            using System.Resources;
            public static class Reader
            {
                public static string Get(string k) =>
                    new ResourceManager("Test.Strings", typeof(Reader).Assembly).GetString(k)!;
            }
            """;

        var resBytes = BuildResources(("secret", "SharedSecretResourcePayload"));
        var input = CompileAssembly(
            source,
            "DistinctResourceTags",
            OutputKind.DynamicallyLinkedLibrary,
            OptimizationLevel.Release,
            new ResourceDescription("Test.Strings.resources", () => new MemoryStream(resBytes), isPublic: true));

        async Task<string> EncryptAndReadTagAsync()
        {
            using var module = ModuleDefMD.Load(await File.ReadAllBytesAsync(input));
            var context = PipelineContext.ForAssembly(module, new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption =
                {
                    Enabled = true,
                    EncryptConstantStrings = false,
                    EncryptResourceStrings = true,
                    MinStringLength = 3
                }
            });
            var result = await new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance)
                .ObfuscateAsync(context);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var res = module.Resources.OfType<EmbeddedResource>().Single();
            var value = ReadResourceStrings(res)["secret"];
            return value[..StringEncryptionObfuscator.ResourceCipherTagLength];
        }

        var tag1 = await EncryptAndReadTagAsync();
        var tag2 = await EncryptAndReadTagAsync();

        tag1.Length.ShouldBe(6);
        tag2.Length.ShouldBe(6);
        tag1.ShouldNotBe(tag2);
        tag1.StartsWith("\u0001\u0002\u000E", StringComparison.Ordinal).ShouldBeFalse();
        tag2.StartsWith("\u0001\u0002\u000E", StringComparison.Ordinal).ShouldBeFalse();
    }

    #endregion

    #region OBF-014: Assembly-Unique / InternalsVisibleTo-Safe Source Helper Naming

    [Fact]
    public async Task SourceObfuscation_InternalsVisibleTo_ProducesDistinctHelpersAndCompilesWithCS0436AsError()
    {
        const string sourceA = """
            using System.Runtime.CompilerServices;

            [assembly: InternalsVisibleTo("AssemblyB")]

            namespace SharedCore
            {
                internal static class InternalVault
                {
                    internal static string FormatSecret(int input)
                    {
                        int offset = 4096;
                        if (input > 10)
                            return "VaultHigh:" + (input + offset);
                        return "VaultLow:" + (input + 1024);
                    }
                }

                public static class PublicApi
                {
                    public static string Describe(int v) => InternalVault.FormatSecret(v);
                }
            }
            """;

        const string sourceB = """
            namespace ConsumerApp
            {
                public static class AppRunner
                {
                    public static string Run(int value)
                    {
                        string fromInternal = SharedCore.InternalVault.FormatSecret(value);
                        string fromPublic = SharedCore.PublicApi.Describe(value + 5);
                        if (value > 0)
                            return "ConsumerOk:" + fromInternal + "|" + fromPublic + ":" + (value + 2048);
                        return "ConsumerNeg:" + fromInternal + "|" + fromPublic;
                    }
                }
            }
            """;

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = RuntimeProfile.Default,
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256, MinStringLength = 3 },
            ConstantEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor, IntegerThreshold = 2 },
            Protection = { AntiDebug = true },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Combined, Intensity = 100 },
            Metadata = { RemoveDebugInfo = false, RemoveAttributes = false, StripDocumentation = false },
            SymbolRenaming = { Enabled = false }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var pipeline = container.Resolve<IObfuscationPipeline>();

        // 1. Obfuscate AssemblyA.
        var compA = CSharpCompilation.Create(
            "AssemblyA",
            [CSharpSyntaxTree.ParseText(sourceA, path: "Vault.cs")],
            FullReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var ctxA = PipelineContext.ForSourceCode(compA, settings);
        var resA = await pipeline.ExecuteAsync(ctxA);
        resA.Success.ShouldBeTrue(resA.ErrorMessage);

        var roundTrippedA = RoundTripCompilation(ctxA.Compilation!, treatWarningsAndCs0436AsErrors: true);
        var diagA = roundTrippedA.GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToList();
        diagA.ShouldBeEmpty(string.Join("\n", diagA));

        byte[] asmABytes;
        using (var msA = new MemoryStream())
        {
            var emitA = roundTrippedA.Emit(msA);
            emitA.Success.ShouldBeTrue(string.Join("\n", emitA.Diagnostics));
            asmABytes = msA.ToArray();
        }

        // 2. Compile & obfuscate AssemblyB referencing obfuscated AssemblyA (with InternalsVisibleTo active).
        var refA = MetadataReference.CreateFromImage(asmABytes);
        var compB = CSharpCompilation.Create(
            "AssemblyB",
            [CSharpSyntaxTree.ParseText(sourceB, path: "Runner.cs")],
            FullReferences.Value.Append(refA),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var ctxB = PipelineContext.ForSourceCode(compB, settings);
        var resB = await pipeline.ExecuteAsync(ctxB);
        resB.Success.ShouldBeTrue(resB.ErrorMessage);

        // Compile AssemblyB with CS0436 promoted to Error and TreatWarningsAsErrors = true.
        var roundTrippedB = RoundTripCompilation(ctxB.Compilation!, treatWarningsAndCs0436AsErrors: true);
        var diagB = roundTrippedB.GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning || d.Id == "CS0436")
            .ToList();
        diagB.ShouldBeEmpty(string.Join("\n", diagB));

        byte[] asmBBytes;
        using (var msB = new MemoryStream())
        {
            var emitB = roundTrippedB.Emit(msB);
            emitB.Success.ShouldBeTrue(string.Join("\n", emitB.Diagnostics));
            asmBBytes = msB.ToArray();
        }

        // 3. Verify distinct assembly-fingerprinted helper names in AssemblyA vs AssemblyB.
        var hashA = ExpectedHexSuffix("AssemblyA");
        var hashB = ExpectedHexSuffix("AssemblyB");
        hashA.ShouldNotBe(hashB);

        var textA = string.Join("\n", roundTrippedA.SyntaxTrees.Select(t => t.ToString()));
        var textB = string.Join("\n", roundTrippedB.SyntaxTrees.Select(t => t.ToString()));

        textA.ShouldContain($"__ObfyStringDecryptor_{hashA}");
        textA.ShouldContain($"__ObfyConstantDecryptor_{hashA}");
        textA.ShouldContain($"__ObfyAntiDebug_{hashA}");

        textB.ShouldContain($"__ObfyStringDecryptor_{hashB}");
        textB.ShouldContain($"__ObfyConstantDecryptor_{hashB}");
        textB.ShouldContain($"__ObfyAntiDebug_{hashB}");
        textB.ShouldNotContain($"__ObfyStringDecryptor_{hashA}");
        textB.ShouldNotContain($"__ObfyConstantDecryptor_{hashA}");
        textB.ShouldNotContain($"__ObfyAntiDebug_{hashA}");

        // 4. Load both assemblies and verify runtime execution across the IVT boundary.
        if (CanSafelyExecuteAntiDebugInProcess())
        {
            var alc = new AssemblyLoadContext($"w9-ivt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                using (var loadA = new MemoryStream(asmABytes))
                    alc.LoadFromStream(loadA);
                System.Reflection.Assembly asmB;
                using (var loadB = new MemoryStream(asmBBytes))
                    asmB = alc.LoadFromStream(loadB);
                var runner = asmB.GetType("ConsumerApp.AppRunner")!;
                var run = runner.GetMethod("Run")!;

                ((string)run.Invoke(null, [20])!).ShouldBe("ConsumerOk:VaultHigh:4116|VaultHigh:4121:2068");
                ((string)run.Invoke(null, [3])!).ShouldBe("ConsumerOk:VaultLow:1027|VaultLow:1032:2051");
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public async Task SourceRuntimeHelper_SkipsMetadataCollidingHelperInReferencedAssembly_AndSupportsUnnamedAndRenamer()
    {
        // 1. Referenced assembly with the exact same AssemblyName and [InternalsVisibleTo] already defines
        //    Obfy.Runtime.__ObfyStringDecryptor_<hash>: ChooseHelperName must skip to _1 and compile cleanly with CS0436=Error.
        const string sharedName = "CollidingAssemblyName";
        var suffix = ExpectedHexSuffix(sharedName);
        var collidingSource = $$"""
            using System.Runtime.CompilerServices;
            [assembly: InternalsVisibleTo("{{sharedName}}")]
            namespace Obfy.Runtime
            {
                internal static class __ObfyStringDecryptor_{{suffix}}
                {
                    internal static string Decrypt(string s) => s;
                }
            }
            namespace Lib
            {
                public static class Greeter
                {
                    public static string Hello() => "from-ref";
                }
            }
            """;

        var collidingComp = CSharpCompilation.Create(
            sharedName,
            [CSharpSyntaxTree.ParseText(collidingSource, path: "Ref.cs")],
            FullReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        byte[] collidingBytes;
        using (var ms = new MemoryStream())
        {
            var emit = collidingComp.Emit(ms);
            emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics));
            collidingBytes = ms.ToArray();
        }

        const string consumerSource = """
            public static class Consumer
            {
                public static string GetSecret() => "DistinctConsumerSecret";
            }
            """;
        var consumerComp = CSharpCompilation.Create(
            sharedName,
            [CSharpSyntaxTree.ParseText(consumerSource, path: "Consumer.cs")],
            FullReferences.Value.Append(MetadataReference.CreateFromImage(collidingBytes)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var strCtx = PipelineContext.ForSourceCode(
            consumerComp,
            new ObfySettings { StringEncryption = { Enabled = true, MinStringLength = 3 } });
        var strRes = await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance).ObfuscateAsync(strCtx);
        strRes.Success.ShouldBeTrue(strRes.ErrorMessage);

        var consumerText = string.Join("\n", strCtx.Compilation!.SyntaxTrees.Select(t => t.ToString()));
        consumerText.ShouldContain($"__ObfyStringDecryptor_{suffix}_1");

        var checkedConsumer = RoundTripCompilation(strCtx.Compilation!, treatWarningsAndCs0436AsErrors: true);
        var consumerDiags = checkedConsumer.GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning || d.Id == "CS0436")
            .ToList();
        consumerDiags.ShouldBeEmpty(string.Join("\n", consumerDiags));

        // 2. Unnamed compilation gets a deterministic 8-lowercase-hex-char suffix from syntax trees.
        var unnamedA = CSharpCompilation.Create(
            null,
            [CSharpSyntaxTree.ParseText("class C { string M() => \"abc\"; }", path: "C.cs")],
            FullReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var unnamedB = CSharpCompilation.Create(
            null,
            [CSharpSyntaxTree.ParseText("class C { string M() => \"abc\"; }", path: "C.cs")],
            FullReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var unnamedC = CSharpCompilation.Create(
            null,
            [CSharpSyntaxTree.ParseText("class C { string M() => \"xyz\"; }", path: "C.cs")],
            FullReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var chosenA = SourceRuntimeHelper.ChooseHelperName(unnamedA, "__ObfyStringDecryptor");
        var chosenB = SourceRuntimeHelper.ChooseHelperName(unnamedB, "__ObfyStringDecryptor");
        var chosenC = SourceRuntimeHelper.ChooseHelperName(unnamedC, "__ObfyStringDecryptor");

        chosenA.ShouldBe(chosenB);
        chosenA.ShouldNotBe(chosenC);
        chosenA.ShouldStartWith("__ObfyStringDecryptor_");
        chosenA["__ObfyStringDecryptor_".Length..].Length.ShouldBe(8);

        // 3. SourceSymbolRenamer preserves suffixed __Obfy*_<hash> helpers while renaming user symbols.
        var renamerSettings = new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false, Mode = NamingMode.Sequential }
        };
        var renameComp = CSharpCompilation.Create(
            "RenameVerifyAsm",
            [CSharpSyntaxTree.ParseText("namespace App { class SecretService { string Read() => \"SensitiveText\"; } }", path: "Svc.cs")],
            FullReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var renameCtx = PipelineContext.ForSourceCode(renameComp, renamerSettings);
        (await new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance).ObfuscateAsync(renameCtx)).Success.ShouldBeTrue();
        (await new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance).ObfuscateAsync(renameCtx)).Success.ShouldBeTrue();

        var renameSuffix = ExpectedHexSuffix("RenameVerifyAsm");
        var renamedText = string.Join("\n", renameCtx.Compilation!.SyntaxTrees.Select(t => t.ToString()));
        renamedText.ShouldContain($"internal static class __ObfyStringDecryptor_{renameSuffix}");
        renamedText.ShouldNotContain("SecretService");
    }

    #endregion
}
