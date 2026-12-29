using System.Reflection;
using System.Runtime.Loader;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Obfuscators.Source;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Wave 18 (COMP-07): Deterministic reproducible-build mode (--reproducible / --seed),
/// solution-wide [InternalsVisibleTo] closure, and merged solution symbol maps with stack-trace decoding.
/// </summary>
public class Wave18ReproducibleAndIvtClosureTests : IDisposable
{
    private readonly string _tempDir;

    public Wave18ReproducibleAndIvtClosureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "obfy-wave18-comp07-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static (ObfuscationService Service, ClosedSetProcessor ClosedSet) CreateServices()
    {
        var nameGen = new NameGenerator();
        var renamer = new SymbolRenamingObfuscator(nameGen, NullLogger<SymbolRenamingObfuscator>.Instance);
        IObfuscator[] obfuscators =
        [
            new DependencyEmbeddingObfuscator(NullLogger<DependencyEmbeddingObfuscator>.Instance),
            new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance),
            new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance),
            new ResourceEncryptionObfuscator(NullLogger<ResourceEncryptionObfuscator>.Instance),
            new ShelfLifeObfuscator(NullLogger<ShelfLifeObfuscator>.Instance),
            new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance),
            new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance),
            new AntiDecompilerObfuscator(NullLogger<AntiDecompilerObfuscator>.Instance),
            new WatermarkObfuscator(NullLogger<WatermarkObfuscator>.Instance),
            new AntiTamperObfuscator(NullLogger<AntiTamperObfuscator>.Instance),
            new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance),
            new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance),
            new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance),
            renamer,
            new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance),
            new SourceStringEncryptor(NullLogger<SourceStringEncryptor>.Instance),
            new SourceConstantEncryptor(NullLogger<SourceConstantEncryptor>.Instance),
            new SourceControlFlowObfuscator(NullLogger<SourceControlFlowObfuscator>.Instance),
            new SourceSymbolRenamer(new NameGenerator(), NullLogger<SourceSymbolRenamer>.Instance),
            new SourceMetadataRemoval(NullLogger<SourceMetadataRemoval>.Instance)
        ];

        var pipeline = new ObfuscationPipeline(obfuscators, NullLogger<ObfuscationPipeline>.Instance);
        var assemblyProcessor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);
        var sourceProcessor = new SourceProcessor(NullLogger<SourceProcessor>.Instance);
        var merger = new AssemblyMerger(NullLogger<AssemblyMerger>.Instance);
        var closedSet = new ClosedSetProcessor(NullLogger<ClosedSetProcessor>.Instance, pipeline, assemblyProcessor, renamer);
        var service = new ObfuscationService(
            assemblyProcessor,
            sourceProcessor,
            pipeline,
            merger,
            NullLogger<ObfuscationService>.Instance,
            closedSet);
        return (service, closedSet);
    }

    private string CompileAssembly(
        string source,
        string name,
        OutputKind kind = OutputKind.DynamicallyLinkedLibrary,
        params string[] extraReferencePaths)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Private.CoreLib.dll"))
        };
        foreach (var path in extraReferencePaths)
            refs.Add(MetadataReference.CreateFromFile(path));

        var compilation = CSharpCompilation.Create(
            name,
            [syntaxTree],
            refs,
            new CSharpCompilationOptions(kind, optimizationLevel: OptimizationLevel.Release));

        var ext = kind == OutputKind.ConsoleApplication ? ".exe" : ".dll";
        var outPath = Path.Combine(_tempDir, name + ext);
        var emit = compilation.Emit(outPath);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics));

        if (kind == OutputKind.ConsoleApplication)
        {
            var tfm = $"net{Environment.Version.Major}.{Environment.Version.Minor}";
            var fwVer = $"{Environment.Version.Major}.{Environment.Version.Minor}.0";
            File.WriteAllText(Path.Combine(_tempDir, name + ".runtimeconfig.json"), $$"""
                {
                  "runtimeOptions": {
                    "tfm": "{{tfm}}",
                    "framework": {
                      "name": "Microsoft.NETCore.App",
                      "version": "{{fwVer}}"
                    }
                  }
                }
                """);
        }

        return outPath;
    }

    [Fact]
    public async Task ReproducibleMode_ExplicitAndAutoSeed_ProducesByteIdenticalAssembliesAndMaps()
    {
        const string source = """
            using System;

            namespace DemoApp
            {
                internal sealed class Helper
                {
                    private readonly int _bias;
                    public Helper(int bias) => _bias = bias;
                    public int Compute(int n)
                    {
                        int acc = _bias;
                        for (int i = 1; i <= n; i++)
                            acc += (i * 7) ^ 0x1357;
                        return acc;
                    }
                    public string Tag() => "repro-secret-value-" + _bias;
                }

                public static class Entry
                {
                    public static string Run(int x)
                    {
                        var h = new Helper(x);
                        return h.Tag() + ":" + h.Compute(5);
                    }
                }
            }
            """;

        var inputDll = CompileAssembly(source, "ReproTarget");

        ObfySettings BuildSettings(string? seed) => new()
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = seed,
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256 },
            ConstantEncryption = { Enabled = true, EnableMbaExpressions = true },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Combined, Intensity = 80, OutlineMethods = true },
            SymbolRenaming = { Enabled = true, Mode = NamingMode.Unreadable, PreservePublicApi = true, OverloadInduction = true },
            Virtualization = { Enabled = true, MaxMethods = 8 },
            Watermark = { Enabled = true, Id = "repro-wm-1", Steganographic = true },
            Protection =
            {
                AntiDebug = true,
                AntiDecompiler = { Enabled = true },
                AntiTamper = { Enabled = true },
                ReferenceProxy = true
            },
            Metadata = { RemoveDebugInfo = true }
        };

        var outA = Path.Combine(_tempDir, "repro-a", "ReproTarget.dll");
        var outB = Path.Combine(_tempDir, "repro-b", "ReproTarget.dll");
        var outDifferentSeed = Path.Combine(_tempDir, "repro-c", "ReproTarget.dll");
        var mapA = Path.Combine(_tempDir, "map-a.json");
        var mapB = Path.Combine(_tempDir, "map-b.json");

        var (svc1, _) = CreateServices();
        var (svc2, _) = CreateServices();
        var (svc3, _) = CreateServices();

        var resA = await svc1.ObfuscateAsync(inputDll, outA, BuildSettings("commit-abc123"));
        var resB = await svc2.ObfuscateAsync(inputDll, outB, BuildSettings("commit-abc123"));
        var resC = await svc3.ObfuscateAsync(inputDll, outDifferentSeed, BuildSettings("commit-def456"));

        resA.Success.ShouldBeTrue(resA.ErrorMessage);
        resB.Success.ShouldBeTrue(resB.ErrorMessage);
        resC.Success.ShouldBeTrue(resC.ErrorMessage);

        var bytesA = await File.ReadAllBytesAsync(outA);
        var bytesB = await File.ReadAllBytesAsync(outB);
        var bytesC = await File.ReadAllBytesAsync(outDifferentSeed);

        bytesA.SequenceEqual(bytesB).ShouldBeTrue("Same seed + same input must emit byte-for-byte identical assemblies.");
        bytesA.SequenceEqual(bytesC).ShouldBeFalse("Distinct seeds must emit distinct obfuscated assemblies.");

        await svc1.WriteSymbolMapAsync(resA.SymbolMap, mapA);
        await svc2.WriteSymbolMapAsync(resB.SymbolMap, mapB);
        (await File.ReadAllTextAsync(mapA)).ShouldBe(await File.ReadAllTextAsync(mapB));

        // Verify auto-seed (Reproducible = true, Seed = null) is also byte-identical across runs.
        var auto1 = Path.Combine(_tempDir, "auto-1", "ReproTarget.dll");
        var auto2 = Path.Combine(_tempDir, "auto-2", "ReproTarget.dll");
        var (svcAuto1, _) = CreateServices();
        var (svcAuto2, _) = CreateServices();
        (await svcAuto1.ObfuscateAsync(inputDll, auto1, BuildSettings(null))).Success.ShouldBeTrue();
        (await svcAuto2.ObfuscateAsync(inputDll, auto2, BuildSettings(null))).Success.ShouldBeTrue();
        File.ReadAllBytes(auto1).SequenceEqual(File.ReadAllBytes(auto2)).ShouldBeTrue();

        // Execute the reproducible output to verify runtime behavior is intact.
        var alc = new AssemblyLoadContext($"repro-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outA);
            var run = asm.GetType("DemoApp.Entry")!.GetMethod("Run")!;
            var expected = "repro-secret-value-10:" + (10 + ((1 * 7) ^ 0x1357) + ((2 * 7) ^ 0x1357) + ((3 * 7) ^ 0x1357) + ((4 * 7) ^ 0x1357) + ((5 * 7) ^ 0x1357));
            ((string)run.Invoke(null, [10])!).ShouldBe(expected);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task ReproducibleMode_SourceCodeObfuscation_ProducesIdenticalOutput()
    {
        const string src = """
            using System;
            namespace SrcRepro
            {
                public class Calc
                {
                    private string Secret() => "hello-repro-source";
                    public int Sum(int n)
                    {
                        int total = 0;
                        for (int i = 0; i < n; i++)
                            total += i + 42;
                        return total + Secret().Length;
                    }
                }
            }
            """;

        var inFile = Path.Combine(_tempDir, "Calc.cs");
        await File.WriteAllTextAsync(inFile, src);

        ObfySettings MakeSettings() => new()
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = "source-seed-42",
            StringEncryption = { Enabled = true },
            ConstantEncryption = { Enabled = true },
            ControlFlow = { Enabled = true, Intensity = 100 },
            SymbolRenaming = { Enabled = true, Mode = NamingMode.Unreadable, PreservePublicApi = true }
        };

        var out1 = Path.Combine(_tempDir, "src-out-1", "Calc.cs");
        var out2 = Path.Combine(_tempDir, "src-out-2", "Calc.cs");
        var (s1, _) = CreateServices();
        var (s2, _) = CreateServices();

        var r1 = await s1.ObfuscateAsync(inFile, out1, MakeSettings());
        var r2 = await s2.ObfuscateAsync(inFile, out2, MakeSettings());
        r1.Success.ShouldBeTrue(r1.ErrorMessage);
        r2.Success.ShouldBeTrue(r2.ErrorMessage);

        (await File.ReadAllTextAsync(out1)).ShouldBe(await File.ReadAllTextAsync(out2));
    }

    [Fact]
    public async Task ReproducibleMode_NativePackedExeWithPolyKdf_ProducesByteIdenticalExecutable()
    {
        const string source = """
            using System;
            public static class Program
            {
                public static void Main() => Console.WriteLine("PACK_REPRO_OK");
            }
            """;

        var inputExe = CompileAssembly(source, "PackReproApp", OutputKind.ConsoleApplication);
        var rid = OperatingSystem.IsWindows() ? "win-x64"
            : OperatingSystem.IsLinux() ? "linux-x64"
            : "osx-arm64";

        ObfySettings MakeSettings() => new()
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = "pack-seed-99",
            StringEncryption = { Enabled = true },
            SymbolRenaming = { Enabled = true, Mode = NamingMode.Random, PreservePublicApi = false },
            Packing = { Enabled = true, Rid = rid, PolymorphicKeySchedule = true }
        };

        var out1 = Path.Combine(_tempDir, "pack-1", "PackReproApp.exe");
        var out2 = Path.Combine(_tempDir, "pack-2", "PackReproApp.exe");
        var (s1, _) = CreateServices();
        var (s2, _) = CreateServices();

        var r1 = await s1.ObfuscateAsync(inputExe, out1, MakeSettings());
        var r2 = await s2.ObfuscateAsync(inputExe, out2, MakeSettings());
        r1.Success.ShouldBeTrue(r1.ErrorMessage);
        r2.Success.ShouldBeTrue(r2.ErrorMessage);

        var actual1 = OperatingSystem.IsWindows() ? out1 : NativePacker.OutputPathFor(out1, rid);
        var actual2 = OperatingSystem.IsWindows() ? out2 : NativePacker.OutputPathFor(out2, rid);
        File.ReadAllBytes(actual1).SequenceEqual(File.ReadAllBytes(actual2))
            .ShouldBeTrue("Reproducible native packing with PolymorphicKeySchedule must emit byte-identical executables.");
    }

    [Fact]
    public async Task ClosedSet_InternalsVisibleTo_InSetFriendRenamesCohesively_AndIsReproducible()
    {
        var libPath = CompileAssembly("""
            using System.Runtime.CompilerServices;
            [assembly: InternalsVisibleTo("IvtApp")]
            namespace IvtSolution
            {
                internal static class InternalVault
                {
                    internal static int SecretFormula(int x) => x * 11 + 3;
                    internal static string Tag => "vault-ok";
                }
            }
            """, "IvtCore", OutputKind.DynamicallyLinkedLibrary);

        var appPath = CompileAssembly("""
            using IvtSolution;
            public static class Program
            {
                public static void Main() { }
                public static string Run(int x) => InternalVault.Tag + ":" + InternalVault.SecretFormula(x);
            }
            """, "IvtApp", OutputKind.ConsoleApplication, libPath);

        ObfySettings MakeSettings() => new()
        {
            Level = ObfuscationLevel.Custom,
            Reproducible = true,
            Seed = "ivt-closed-seed-7",
            StringEncryption = { Enabled = true },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = true,
                PreserveInternalsVisibleTo = true
            }
        };

        var outDir1 = Path.Combine(_tempDir, "ivt-closed-1");
        var outDir2 = Path.Combine(_tempDir, "ivt-closed-2");

        var (_, closed1) = CreateServices();
        var (_, closed2) = CreateServices();

        var res1 = await closed1.ExecuteAsync([ClosedSetInput.From(libPath), ClosedSetInput.From(appPath)], outDir1, MakeSettings());
        var res2 = await closed2.ExecuteAsync([ClosedSetInput.From(libPath), ClosedSetInput.From(appPath)], outDir2, MakeSettings());

        res1.Success.ShouldBeTrue(res1.ErrorMessage);
        res2.Success.ShouldBeTrue(res2.ErrorMessage);

        // Because IvtApp IS inside the closed set, no external-friend preservation warning should appear
        // and InternalVault + SecretFormula must be renamed cohesively across both assemblies!
        res1.ModuleResults.SelectMany(m => m.Warnings)
            .Any(w => w.Contains("InternalsVisibleTo:", StringComparison.Ordinal))
            .ShouldBeFalse();

        using (var mod = ModuleDefMD.Load(Path.Combine(outDir1, "IvtCore.dll")))
        {
            mod.Types.Any(t => t.Name == "InternalVault").ShouldBeFalse(
                "In-set friend internals should be renamed across the closed set.");
        }

        // Byte-for-byte reproducible across both assemblies and merged symbol map!
        File.ReadAllBytes(Path.Combine(outDir1, "IvtCore.dll"))
            .SequenceEqual(File.ReadAllBytes(Path.Combine(outDir2, "IvtCore.dll"))).ShouldBeTrue();
        File.ReadAllBytes(Path.Combine(outDir1, "IvtApp.exe"))
            .SequenceEqual(File.ReadAllBytes(Path.Combine(outDir2, "IvtApp.exe"))).ShouldBeTrue();
        res1.SymbolMap.ShouldBe(res2.SymbolMap);

        // Execute obfuscated closed set live to confirm cross-assembly internal calls still work!
        var alc = new AssemblyLoadContext($"ivt-in-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            alc.LoadFromAssemblyPath(Path.Combine(outDir1, "IvtCore.dll"));
            var appAsm = alc.LoadFromAssemblyPath(Path.Combine(outDir1, "IvtApp.exe"));
            var run = appAsm.GetType("Program")!.GetMethod("Run")!;
            ((string)run.Invoke(null, [4])!).ShouldBe("vault-ok:47");
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task InternalsVisibleTo_ExternalFriendOutsideSet_PreservesFriendVisibleInternals_StillRenamesPrivates()
    {
        var libPath = CompileAssembly("""
            using System.Runtime.CompilerServices;
            [assembly: InternalsVisibleTo("UnobfuscatedExternalTests")]
            namespace CoreArea
            {
                internal sealed class FriendVisibleService
                {
                    internal int Compute(int x) => PrivateHelper(x);
                    private int PrivateHelper(int x) => x * 9 + 1;
                }
            }
            """, "FriendLib", OutputKind.DynamicallyLinkedLibrary);

        // Compiled against original FriendLib and intentionally NOT obfuscated (external friend).
        var externalTestPath = CompileAssembly("""
            using CoreArea;
            public static class ExternalHarness
            {
                public static int CallFriend(int x) => new FriendVisibleService().Compute(x);
            }
            """, "UnobfuscatedExternalTests", OutputKind.DynamicallyLinkedLibrary, libPath);

        var outLib = Path.Combine(_tempDir, "ext-friend-out", "FriendLib.dll");
        var (svc, _) = CreateServices();
        var res = await svc.ObfuscateAsync(libPath, outLib, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            ControlFlow = { Enabled = false },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                PreserveInternalsVisibleTo = true
            }
        });

        res.Success.ShouldBeTrue(res.ErrorMessage);
        res.Warnings.ShouldContain(w => w.Contains("UnobfuscatedExternalTests", StringComparison.Ordinal));

        using (var mod = ModuleDefMD.Load(outLib))
        {
            var svcType = mod.Types.SingleOrDefault(t => t.FullName == "CoreArea.FriendVisibleService");
            svcType.ShouldNotBeNull("Friend-visible internal type must be preserved when external friend is outside the set.");
            svcType!.FindMethod("Compute").ShouldNotBeNull();
            svcType.FindMethod("PrivateHelper").ShouldBeNull("Private members must still be renamed even when external friends exist.");
        }

        // Load obfuscated FriendLib alongside UNOBFUSCATED external friend assembly and execute!
        var alc = new AssemblyLoadContext($"ivt-ext-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            alc.LoadFromAssemblyPath(outLib);
            var extAsm = alc.LoadFromAssemblyPath(externalTestPath);
            var callFriend = extAsm.GetType("ExternalHarness")!.GetMethod("CallFriend")!;
            ((int)callFriend.Invoke(null, [5])!).ShouldBe(46);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void SymbolMapMerger_DisambiguatesCollidingModules_AndStackTraceDecoderDecodesBoth()
    {
        var mapA = new Dictionary<string, string>
        {
            ["Namespace:Shared"] = "nsA",
            ["Type:Shared.Worker"] = "tA",
            ["Method:Shared.Worker.Run(System.Int32 ())"] = "mA"
        };
        var mapB = new Dictionary<string, string>
        {
            ["Namespace:Shared"] = "nsB",
            ["Type:Shared.Worker"] = "tB",
            ["Method:Shared.Worker.Run(System.Int32 ())"] = "mB",
            ["Type:OnlyB.Extra"] = "eB",
            ["Method:OnlyB.Extra.Exec(System.Void ())"] = "xB"
        };

        var merged = SymbolMapMerger.Merge([("LibA.dll", mapA), ("LibB.dll", mapB)]);

        merged.Keys.ShouldContain("Type:[LibA.dll] Shared.Worker");
        merged.Keys.ShouldContain("Type:[LibB.dll] Shared.Worker");
        merged.Keys.ShouldContain("Method:[LibA.dll] Shared.Worker.Run(System.Int32 ())");
        merged.Keys.ShouldContain("Method:[LibB.dll] Shared.Worker.Run(System.Int32 ())");
        merged.Keys.ShouldContain("Type:OnlyB.Extra");

        var decoder = new StackTraceDecoder();
        const string trace = """
            System.InvalidOperationException: boom
               at nsA.tA.mA()
               at nsB.tB.mB()
               at OnlyB.eB.xB()
            """;
        var decoded = decoder.Decode(trace, merged);
        decoded.DecodedText.ShouldContain("Shared.Worker.Run()");
        decoded.DecodedText.ShouldContain("OnlyB.Extra.Exec()");
        decoded.Frames.Count(f => f.Status == StackFrameMatchKind.Resolved).ShouldBe(3);
    }
}
