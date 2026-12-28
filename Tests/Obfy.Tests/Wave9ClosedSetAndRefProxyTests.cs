using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Models.Solution;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services.Solution;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave9ClosedSetAndRefProxyTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave9");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region OBF-010: Closed-Set Obfuscated Dependency Embedding

    [Fact]
    public async Task ClosedSet_DependencyEmbedding_EmbedsObfuscatedDependency_AndRunsStandaloneWithAntiTamper()
    {
        const string libSource = """
            namespace EmbeddedLib;

            internal static class SecretStrings
            {
                internal static string Token() => "TopSecretEmbeddedLibString";
            }

            public static class LibEntry
            {
                public static string Greet(string name) => SecretStrings.Token() + ":" + name;
            }
            """;

        const string appSource = """
            using EmbeddedLib;

            public static class Program
            {
                public static void Main() { }
                public static string Run() => LibEntry.Greet("world");
            }
            """;

        var buildDir = Path.Combine(_dir, "obf010-build");
        var libPath = CoreServicesTestSupport.CompileLibrary(buildDir, "Lib", libSource);
        var appPath = CoreServicesTestSupport.CompileExe(buildDir, "App", appSource, libPath);
        var outputDir = Path.Combine(_dir, "obf010-out");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            DependencyEmbedding = { Enabled = true },
            StringEncryption = { Enabled = true, MinStringLength = 4 },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                RenameTypes = true,
                RenameMethods = true,
                RenameFields = true
            },
            Protection =
            {
                AntiTamper =
                {
                    Enabled = true,
                    CheckEntryPoint = true,
                    CheckModuleInitializer = true
                }
            }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IClosedSetProcessor>();

        // Pass App before Lib to verify dependency post-order saves Lib before App.
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = appPath, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = libPath, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var outApp = Path.Combine(outputDir, "App.exe");
        var outLib = Path.Combine(outputDir, "Lib.dll");
        File.Exists(outApp).ShouldBeTrue();
        File.Exists(outLib).ShouldBeTrue();

        var appResult = result.ModuleResults[0];
        var renamedEmbedSimpleName = appResult.SymbolMap["Type:Obfy.Runtime.<Embed>"];
        var renamedEmbedNamespace = appResult.SymbolMap.GetValueOrDefault("Namespace:Obfy.Runtime", "Obfy.Runtime");
        // RenameEntryPoint defaults to false, so Program keeps its name when not present in SymbolMap.
        var renamedProgramName = appResult.SymbolMap.GetValueOrDefault("Type:Program", "Program");

        byte[] encryptedResourceBytes;
        string embedTypeFullName;
        using (var appMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outApp)))
        {
            embedTypeFullName = appMod.GetTypes()
                .Single(t => t.Namespace.String == renamedEmbedNamespace && t.Name.String == renamedEmbedSimpleName)
                .FullName;
            var embeddedRes = appMod.Resources
                .OfType<EmbeddedResource>()
                .Single(r => r.Name.String == DependencyEmbeddingObfuscator.ResourcePrefix + "Lib.dll");
            encryptedResourceBytes = embeddedRes.CreateReader().ToArray();
        }

        var decryptedLibBytes = DecryptEmbeddedAssembly(outApp, embedTypeFullName, encryptedResourceBytes);
        var rawInputLibBytes = await File.ReadAllBytesAsync(libPath);
        decryptedLibBytes.ShouldNotBe(rawInputLibBytes);
        decryptedLibBytes.ShouldBe(await File.ReadAllBytesAsync(outLib));

        using (var decryptedLibMod = ModuleDefMD.Load(decryptedLibBytes))
        {
            var typeNames = decryptedLibMod.GetTypes().Select(t => t.Name.String).ToList();
            typeNames.ShouldNotContain("SecretStrings");
            typeNames.ShouldNotContain("LibEntry");

            var plainStrings = decryptedLibMod.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Where(i => i.OpCode == OpCodes.Ldstr && i.Operand is string)
                .Select(i => (string)i.Operand!)
                .ToList();
            plainStrings.ShouldNotContain("TopSecretEmbeddedLibString");
        }

        // Copy ONLY App.exe (no Lib.dll) into a fresh isolated folder and run in a clean ALC.
        var isolatedDir = Path.Combine(_dir, "obf010-isolated");
        Directory.CreateDirectory(isolatedDir);
        var isolatedApp = Path.Combine(isolatedDir, "App.exe");
        File.Copy(outApp, isolatedApp);
        File.Exists(Path.Combine(isolatedDir, "Lib.dll")).ShouldBeFalse();

        var runAlc = new AssemblyLoadContext($"obf010-run-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var loadedApp = runAlc.LoadFromAssemblyPath(isolatedApp);
            var programType = loadedApp.GetType(renamedProgramName)!;
            var runMethod = programType
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Single(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0 && m.Name != "Main");
            var output = (string)runMethod.Invoke(null, null)!;
            output.ShouldBe("TopSecretEmbeddedLibString:world");
        }
        finally
        {
            runAlc.Unload();
        }
    }

    private static byte[] DecryptEmbeddedAssembly(string appPath, string embedTypeFullName, byte[] encryptedBytes)
    {
        var alc = new AssemblyLoadContext($"obf010-dec-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(appPath);
            var embedType = asm.GetType(embedTypeFullName)!;
            RuntimeHelpers.RunClassConstructor(embedType.TypeHandle);

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var keyField = embedType.GetFields(flags).Single(f => f.FieldType == typeof(byte[]));
            var key = (byte[])keyField.GetValue(null)!;

            var decryptMethod = embedType.GetMethods(flags).Single(m =>
                m.ReturnType == typeof(byte[]) &&
                m.GetParameters().Length == 2 &&
                m.GetParameters()[0].ParameterType == typeof(byte[]) &&
                m.GetParameters()[1].ParameterType == typeof(byte[]));

            var inflateMethod = embedType.GetMethods(flags).Single(m =>
                m.ReturnType == typeof(byte[]) &&
                m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType == typeof(byte[]));

            var compressed = (byte[])decryptMethod.Invoke(null, [encryptedBytes, key])!;
            return (byte[])inflateMethod.Invoke(null, [compressed])!;
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region OBF-011: Per-TFM AssemblyResolver Isolation

    [Fact]
    public async Task ClosedSet_PerTfmAssemblyResolver_IsolatesSameNamedLibrariesAcrossTfms()
    {
        const string net8LibSource = """
            namespace Shared;

            public class PlatformWorker
            {
                public string Describe() => "net8";
                internal static int Net8InternalCheck() => 101;
            }
            """;

        const string net8AppSource = """
            using Shared;

            public static class Program
            {
                public static void Main() { }
                public static string Run() => new PlatformWorker().Describe();
            }
            """;

        const string winLibSource = """
            namespace Shared;

            public class PlatformWorker
            {
                public string Describe() => "net8-win";
                public string WinOnlyDescribe() => "win-extra";
            }
            """;

        const string winAppSource = """
            using Shared;

            public static class Program
            {
                public static void Main() { }
                public static string Run()
                {
                    var worker = new PlatformWorker();
                    return worker.Describe() + ":" + worker.WinOnlyDescribe();
                }
            }
            """;

        var net8Dir = Path.Combine(_dir, "obf011-in", "bin", "Release", "net8.0");
        var winDir = Path.Combine(_dir, "obf011-in", "bin", "Release", "net8.0-windows");
        var libNet8 = CoreServicesTestSupport.CompileLibrary(net8Dir, "SharedLib", net8LibSource);
        var appNet8 = CoreServicesTestSupport.CompileExe(net8Dir, "App", net8AppSource, libNet8);
        var libWin = CoreServicesTestSupport.CompileLibrary(winDir, "SharedLib", winLibSource);
        var appWin = CoreServicesTestSupport.CompileExe(winDir, "App", winAppSource, libWin);

        var outputDir = Path.Combine(_dir, "obf011-out");
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            Protection =
            {
                ReferenceProxy = true,
                ProxyExternalCalls = true
            },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = false,
                RenameTypes = true,
                RenameMethods = true
            }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IClosedSetProcessor>();
        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = libNet8, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appNet8, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = libWin, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = appWin, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var outLibNet8 = Path.Combine(outputDir, "net8.0", "SharedLib.dll");
        var outAppNet8 = Path.Combine(outputDir, "net8.0", "App.exe");
        var outLibWin = Path.Combine(outputDir, "net8.0-windows", "SharedLib.dll");
        var outAppWin = Path.Combine(outputDir, "net8.0-windows", "App.exe");

        File.Exists(outLibNet8).ShouldBeTrue();
        File.Exists(outAppNet8).ShouldBeTrue();
        File.Exists(outLibWin).ShouldBeTrue();
        File.Exists(outAppWin).ShouldBeTrue();

        // Confirm cross-TFM ProxyExternalCalls actually resolved both PlatformWorker.Describe and
        // PlatformWorker.WinOnlyDescribe in net8.0-windows/App.exe without colliding with net8.0/SharedLib.dll.
        using (var modWin = ModuleDefMD.Load(await File.ReadAllBytesAsync(outAppWin)))
        {
            var calliProxyCount = modWin.GetTypes()
                .SelectMany(t => t.Methods)
                .Count(m => m.HasBody && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Calli));
            calliProxyCount.ShouldBeGreaterThanOrEqualTo(2);
        }

        InvokeClosedSetRun(outAppNet8, outLibNet8, result.ModuleResults[1].SymbolMap.GetValueOrDefault("Type:Program", "Program")).ShouldBe("net8");
        InvokeClosedSetRun(outAppWin, outLibWin, result.ModuleResults[3].SymbolMap.GetValueOrDefault("Type:Program", "Program")).ShouldBe("net8-win:win-extra");
    }

    [Fact]
    public async Task ClosedSet_MixedNet48AndNet80_AddsModernRuntimeSearchPathOnlyToModernBucket()
    {
        var net48Dir = Path.Combine(_dir, "obf011-mixed", "net48");
        var net8Dir = Path.Combine(_dir, "obf011-mixed", "net8.0");
        Directory.CreateDirectory(net48Dir);
        Directory.CreateDirectory(net8Dir);

        // Synthetic net48 module targeting mscorlib 4.0.0.0.
        var net48Path = Path.Combine(net48Dir, "LegacyLib.dll");
        var net48Module = new ModuleDefUser(
            "LegacyLib",
            Guid.NewGuid(),
            AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser("LegacyLib", new Version(1, 0, 0, 0)).Modules.Add(net48Module);
        var legacyType = new TypeDefUser("Legacy", "Worker", net48Module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = dnlib.DotNet.TypeAttributes.Public | dnlib.DotNet.TypeAttributes.Class
        };
        var legacyMethod = new MethodDefUser(
            "Value",
            MethodSig.CreateStatic(net48Module.CorLibTypes.Int32),
            dnlib.DotNet.MethodImplAttributes.IL,
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.CreateLdcI4(7),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        legacyType.Methods.Add(legacyMethod);
        net48Module.Types.Add(legacyType);
        net48Module.Write(net48Path);

        // Real modern .NET module calling BCL static method Math.Abs.
        var net8Path = CoreServicesTestSupport.CompileExe(
            net8Dir,
            "ModernApp",
            """
            using System;
            public static class Program
            {
                public static void Main() { }
                public static int Run(int x) => Math.Abs(x);
            }
            """);

        var capturedNet48HasModernPath = false;
        var capturedNet8HasModernPath = false;

        var spyPipeline = new Moq.Mock<Core.Pipeline.IObfuscationPipeline>();
        spyPipeline
            .Setup(p => p.ExecutePhaseRangeAsync(
                Moq.It.IsAny<PipelineContext>(),
                Moq.It.IsAny<int>(),
                Moq.It.IsAny<int>(),
                Moq.It.IsAny<CancellationToken>()))
            .Callback<PipelineContext, int, int, CancellationToken>((ctx, minPriority, _, _) =>
            {
                if (minPriority == int.MinValue && ctx.Module is not null)
                {
                    var resolver = (AssemblyResolver)ctx.Module.Context.AssemblyResolver;
                    var hasModernCoreLibPath = resolver.PostSearchPaths.Any(dir =>
                        File.Exists(Path.Combine(dir, "System.Private.CoreLib.dll")));
                    if (ctx.Module.Assembly?.Name?.String == "LegacyLib")
                        capturedNet48HasModernPath = hasModernCoreLibPath;
                    else if (ctx.Module.Assembly?.Name?.String == "ModernApp")
                        capturedNet8HasModernPath = hasModernCoreLibPath;
                }
            })
            .ReturnsAsync(ObfuscationResult.Successful(new ObfuscationStatistics()));

        var processor = new ClosedSetProcessor(
            NullLogger<ClosedSetProcessor>.Instance,
            spyPipeline.Object,
            new Core.Services.AssemblyProcessor(NullLogger<Core.Services.AssemblyProcessor>.Instance),
            new SymbolRenamingObfuscator(new Core.Utilities.NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance));

        var outputDir = Path.Combine(_dir, "obf011-mixed-out");
        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;

        var result = await processor.ExecuteAsync(
            [
                new ClosedSetInput { AssemblyPath = net48Path, Hints = new ProjectSettingsHints() },
                new ClosedSetInput { AssemblyPath = net8Path, Hints = new ProjectSettingsHints() }
            ],
            outputDir,
            settings);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        capturedNet48HasModernPath.ShouldBeFalse();
        capturedNet8HasModernPath.ShouldBeTrue();
    }

    private static string InvokeClosedSetRun(string appPath, string libPath, string renamedProgramFullName)
    {
        var alc = new AssemblyLoadContext($"obf011-run-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            alc.LoadFromAssemblyPath(libPath);
            var asm = alc.LoadFromAssemblyPath(appPath);
            var program = asm.GetType(renamedProgramFullName)!;
            var run = program
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Single(m => m.ReturnType == typeof(string) && m.GetParameters().Length == 0 && m.Name != "Main");
            return (string)run.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region OBF-022: ReferenceProxy Permutation, Dummy Args & Internal User-Type Dispersal

    [Fact]
    public async Task ReferenceProxy_DispersesIntoInternalUserTypes_PermutesAndAddsDummyArgs_WhileSkippingUnsafeShapes()
    {
        const string source = """
            using System;

            internal static class InternalAlphaHelper
            {
                internal static int Touch(int x) => x + 1;
            }

            internal sealed class InternalBetaHelper
            {
                private readonly int _seed;
                public InternalBetaHelper(int seed) => _seed = seed;
                public int Combine(int a, int b, string tag) => _seed + a * 10 + b + tag.Length;
            }

            public sealed class MultiArgBox
            {
                public int Sum { get; }
                public MultiArgBox(int a, int b, string label) => Sum = a * 100 + b + label.Length;
            }

            public struct StructCalc
            {
                public int BaseValue;
                public StructCalc(int b) => BaseValue = b;
                public int Add(int x, int y) => BaseValue + x + y;
            }

            public static class PublicEntry
            {
                public static int ComputeWeighted(int a, int b, string tag) => a * 1000 + b * 10 + tag.Length;
                public static void Bump(ref int value, int delta) => value += delta;
                public static int SumSpan(ReadOnlySpan<int> values)
                {
                    var sum = 0;
                    for (var i = 0; i < values.Length; i++)
                        sum += values[i];
                    return sum;
                }

                public static int TailLeaf(int x) => x + 5;
                public static int CallWithTail(int x) => TailLeaf(x);

                public static int RunAll()
                {
                    var w = ComputeWeighted(2, 3, "hi"); // 2000 + 30 + 2 = 2032
                    var t = InternalAlphaHelper.Touch(4); // 5
                    var beta = new InternalBetaHelper(10);
                    var c = beta.Combine(2, 3, "xyz"); // 10 + 20 + 3 + 3 = 36
                    var box = new MultiArgBox(1, 2, "abcd"); // 100 + 2 + 4 = 106
                    var val = 5;
                    Bump(ref val, 7); // 12
                    var sc = new StructCalc(20);
                    var sv = sc.Add(1, 2); // 23
                    int[] arr = [1, 2, 3];
                    var sp = SumSpan(arr); // 6
                    var tl = CallWithTail(4); // 9
                    return w + t + c + box.Sum + val + sv + sp + tl; // 2229
                }
            }
            """;

        var rawPath = CoreServicesTestSupport.CompileLibrary(_dir, "RefProxyWave9Raw", source);
        var patchedPath = Path.Combine(_dir, "RefProxyWave9Patched.dll");

        // Patch PublicEntry.CallWithTail to emit an explicit tail. call prefix.
        using (var patchMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(rawPath)))
        {
            var entry = patchMod.Types.Single(t => t.Name == "PublicEntry");
            var leaf = entry.FindMethod("TailLeaf")!;
            var callWithTail = entry.FindMethod("CallWithTail")!;
            callWithTail.Body = new CilBody
            {
                MaxStack = 8,
                Instructions =
                {
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Tailcall),
                    Instruction.Create(OpCodes.Call, leaf),
                    Instruction.Create(OpCodes.Ret)
                }
            };
            patchMod.Write(patchedPath);
        }

        var outputPath = Path.Combine(_dir, "RefProxyWave9.obf.dll");
        using (var module = ModuleDefMD.Load(await File.ReadAllBytesAsync(patchedPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.ReferenceProxy = true;

            var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var alpha = module.Types.Single(t => t.Name == "InternalAlphaHelper");
            var beta = module.Types.Single(t => t.Name == "InternalBetaHelper");
            var dispersedMethods = alpha.Methods.Concat(beta.Methods)
                .Where(m => m.IsStatic && m.IsAssembly && m.HasBody &&
                            (m.Name.String.StartsWith("P", StringComparison.Ordinal) ||
                             m.Name.String.StartsWith("F", StringComparison.Ordinal)))
                .ToList();
            dispersedMethods.ShouldNotBeEmpty("Proxies must disperse into eligible internal user types.");

            // Any <RefProxy*> bucket whose _ftn/_fm fields are read by dispersed proxies must expose them as Assembly.
            var bucketsWithFields = module.Types
                .Where(t => t.Namespace == "Obfy.Runtime" && t.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal))
                .Where(t => t.FindField("_ftn") is not null)
                .ToList();
            bucketsWithFields.ShouldNotBeEmpty();
            foreach (var bucket in bucketsWithFields)
            {
                var usedOutside = dispersedMethods.Any(m =>
                    m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand is IField f && f.DeclaringType == bucket));
                if (usedOutside)
                {
                    bucket.FindField("_ftn")!.IsAssembly.ShouldBeTrue();
                    bucket.FindField("_fm")!.IsAssembly.ShouldBeTrue();
                }
            }

            // Inspect all proxies across <RefProxy*> and dispersed internal user types.
            var allProxyMethods = module.Types
                .Where(t => t == alpha || t == beta ||
                            (t.Namespace == "Obfy.Runtime" && t.Name.String.StartsWith("<RefProxy", StringComparison.Ordinal)))
                .SelectMany(t => t.Methods)
                .Where(m => m.IsStatic && m.HasBody && !m.IsStaticConstructor &&
                            (m.Name.String.StartsWith("P", StringComparison.Ordinal) ||
                             m.Name.String.StartsWith("F", StringComparison.Ordinal)))
                .ToList();

            // 1. ComputeWeighted(int, int, string): R=3 -> must have >= 4 params (1-2 dummy ints) and non-identity ldarg order.
            var weightedProxy = FindProxyTargeting(module, allProxyMethods, "ComputeWeighted");
            weightedProxy.MethodSig.Params.Count.ShouldBeInRange(4, 5);
            AssertLdargOrderIsNonIdentity(weightedProxy, expectedRealCount: 3);

            // 2. InternalBetaHelper.Combine(this, int, int, string): R=4 -> must have >= 5 params and non-identity order.
            var combineProxy = FindProxyTargeting(module, allProxyMethods, "Combine");
            combineProxy.MethodSig.Params.Count.ShouldBeInRange(5, 6);
            AssertLdargOrderIsNonIdentity(combineProxy, expectedRealCount: 4);

            // 3. MultiArgBox..ctor(int, int, string): R=3 -> factory must have 4-5 params and non-identity order.
            var boxFactory = allProxyMethods.Single(m =>
                m.Body.Instructions.Any(i =>
                    i.OpCode == OpCodes.Newobj &&
                    i.Operand is IMethod ctor &&
                    ctor.DeclaringType.Name == "MultiArgBox"));
            boxFactory.MethodSig.Params.Count.ShouldBeInRange(4, 5);
            AssertLdargOrderIsNonIdentity(boxFactory, expectedRealCount: 3);

            // 4. Unsafe shapes (byref, ValueType receiver) keep identity signature without dummy args;
            // ReadOnlySpan<int> is a GenericInstSig, so CanProxyCommon skips it and keeps the call direct.
            var bumpProxy = FindProxyTargeting(module, allProxyMethods, "Bump");
            bumpProxy.MethodSig.Params.Count.ShouldBe(2);
            AssertLdargOrderIsIdentity(bumpProxy, expectedRealCount: 2);

            var structAddProxy = FindProxyTargeting(module, allProxyMethods, "Add");
            structAddProxy.MethodSig.Params.Count.ShouldBe(3);
            AssertLdargOrderIsIdentity(structAddProxy, expectedRealCount: 3);

            var runAll = module.Types.Single(t => t.Name == "PublicEntry").FindMethod("RunAll")!;
            runAll.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is IMethod target &&
                target.Name == "SumSpan").ShouldBeTrue();

            // 5. tail. prefixed call stays direct.
            var callWithTail = module.Types.Single(t => t.Name == "PublicEntry").FindMethod("CallWithTail")!;
            callWithTail.Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call &&
                i.Operand is IMethod target &&
                target.Name == "TailLeaf").ShouldBeTrue();

            module.Write(outputPath);
        }

        InvokeRunAll(outputPath, "PublicEntry").ShouldBe(2229);
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task ReferenceProxy_WithControlFlowRenamingAndPruning_PreservesBehaviorAcrossProfiles(
        RuntimeProfile profile)
    {
        const string source = """
            internal static class InternalMath
            {
                internal static int Combine(int a, int b, int c)
                {
                    var total = 0;
                    for (var i = 0; i < 3; i++)
                        total += a + b * 2 + c * 3 + i;
                    return total;
                }
            }

            internal sealed class InternalBox
            {
                private readonly int _x;
                public InternalBox(int a, int b) => _x = a * 10 + b;
                public int Compute(int factor, int offset) => _x * factor + offset;
            }

            public static class Entry
            {
                public static int RunAll()
                {
                    var m = InternalMath.Combine(1, 2, 3); // (1 + 4 + 9) * 3 + (0+1+2) = 45
                    var box = new InternalBox(4, 5);       // _x = 45
                    return m + box.Compute(2, 7);          // 45 + 97 = 142
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"RefProxyFull_{profile}", source);
        var outputPath = Path.Combine(_dir, $"RefProxyFull_{profile}.obf.dll");

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Combined, Intensity = 80 },
            Protection =
            {
                ReferenceProxy = true,
                AntiTamper = { Enabled = profile == RuntimeProfile.Default }
            },
            SymbolRenaming =
            {
                Enabled = true,
                Mode = NamingMode.Sequential,
                PreservePublicApi = true,
                RenameTypes = true,
                RenameMethods = true,
                RenameFields = true,
                RenameParameters = true
            },
            Metadata =
            {
                PruneUnusedMetadata = true,
                StripParameterNames = true
            }
        };

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<Core.Services.IObfuscationService>();
        var result = await service.ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var outMod = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            var typeNames = outMod.GetTypes().Select(t => t.Name.String).ToList();
            typeNames.ShouldNotContain("InternalMath");
            typeNames.ShouldNotContain("InternalBox");
            typeNames.ShouldNotContain("<RefProxy>");
        }

        InvokeRunAll(outputPath, "Entry").ShouldBe(142);
    }

    [Fact]
    public async Task ReferenceProxy_ExcludesInternalTypeWithStaticConstructorFromDispersal()
    {
        const string source = """
            using System;

            internal static class LazyConfig
            {
                public static readonly int Value;

                static LazyConfig()
                {
                    if (!Program.Ready)
                        throw new InvalidOperationException("LazyConfig static constructor ran before Program.Ready!");
                    Value = 77;
                }

                public static int GetValue() => Value;
            }

            internal static class PlainHelper
            {
                internal static int Step1(int x) => x + 1;
                internal static int Step2(int x) => x + 2;
                internal static int Step3(int x) => x + 3;
                internal static int Step4(int x) => x + 4;
                internal static int Step5(int x) => x + 5;
                internal static int Step6(int x) => x + 6;
            }

            public static class Program
            {
                public static bool Ready;

                public static int RunBeforeReady()
                {
                    var sum = 0;
                    sum += PlainHelper.Step1(1);
                    sum += PlainHelper.Step2(2);
                    sum += PlainHelper.Step3(3);
                    sum += PlainHelper.Step4(4);
                    sum += PlainHelper.Step5(5);
                    sum += PlainHelper.Step6(6);
                    return sum;
                }

                public static int RunAfterReady()
                {
                    Ready = true;
                    return LazyConfig.GetValue();
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "RefProxyLazyCctorRaw", source);
        var outputPath = Path.Combine(_dir, "RefProxyLazyCctor.obf.dll");

        using (var module = ModuleDefMD.Load(await File.ReadAllBytesAsync(inputPath)))
        {
            var lazyConfig = module.Types.Single(t => t.Name == "LazyConfig");
            var plainHelper = module.Types.Single(t => t.Name == "PlainHelper");
            lazyConfig.FindStaticConstructor().ShouldNotBeNull();
            plainHelper.FindStaticConstructor().ShouldBeNull();
            var lazyMethodCountBefore = lazyConfig.Methods.Count;
            var plainMethodCountBefore = plainHelper.Methods.Count;

            var settings = CoreServicesTestSupport.AllOff();
            settings.Protection.ReferenceProxy = true;

            var result = await new ReferenceProxyObfuscator(NullLogger<ReferenceProxyObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            result.Success.ShouldBeTrue(result.ErrorMessage);

            lazyConfig.Methods.Count.ShouldBe(
                lazyMethodCountBefore,
                "Types with static constructors must never be selected for proxy dispersal.");
            plainHelper.Methods.Count.ShouldBeGreaterThan(
                plainMethodCountBefore,
                "Plain internal helper without a static constructor should still receive dispersed proxies.");

            module.Write(outputPath);
        }

        var alc = new AssemblyLoadContext($"obf022-cctor-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(outputPath);
            var program = asm.GetType("Program")!;
            var beforeResult = (int)program.GetMethod("RunBeforeReady", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, null)!;
            beforeResult.ShouldBe(42);

            var afterResult = (int)program.GetMethod("RunAfterReady", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, null)!;
            afterResult.ShouldBe(77);
        }
        finally
        {
            alc.Unload();
        }
    }

    private static MethodDef FindProxyTargeting(
        ModuleDef module,
        List<MethodDef> proxyMethods,
        string targetMethodName)
    {
        foreach (var proxy in proxyMethods)
        {
            if (proxy.Body.Instructions.Any(i =>
                    (i.OpCode == OpCodes.Ldftn || i.OpCode == OpCodes.Ldvirtftn) &&
                    i.Operand is IMethod m &&
                    m.Name == targetMethodName))
            {
                return proxy;
            }
        }

        foreach (var type in module.GetTypes())
        {
            var cctor = type.FindStaticConstructor();
            if (cctor is null || !cctor.HasBody)
                continue;

            var cctorIns = cctor.Body.Instructions;
            int? mask = null;
            var matchingSlots = new HashSet<int>();
            for (var i = 0; i < cctorIns.Count; i++)
            {
                if (cctorIns[i].OpCode == OpCodes.Stsfld &&
                    cctorIns[i].Operand is IField f &&
                    f.Name == "_fm" &&
                    i > 0 &&
                    cctorIns[i - 1].IsLdcI4())
                {
                    mask = cctorIns[i - 1].GetLdcI4Value();
                }

                if (cctorIns[i].OpCode == OpCodes.Ldftn &&
                    cctorIns[i].Operand is IMethod target &&
                    target.Name == targetMethodName &&
                    i > 0 &&
                    cctorIns[i - 1].IsLdcI4())
                {
                    matchingSlots.Add(cctorIns[i - 1].GetLdcI4Value());
                }
            }

            if (mask is not { } maskVal || matchingSlots.Count == 0)
                continue;

            foreach (var proxy in proxyMethods)
            {
                var ins = proxy.Body.Instructions;
                for (var i = 1; i < ins.Count; i++)
                {
                    if (ins[i - 1].OpCode == OpCodes.Ldsfld &&
                        ins[i - 1].Operand is IField f &&
                        f.Name == "_ftn" &&
                        f.DeclaringType == type &&
                        ins[i].IsLdcI4())
                    {
                        var encodedSlot = ins[i].GetLdcI4Value();
                        // Collect any dummy parameter indices XOR-folded before ldsfld _fm (AUD-017).
                        var foldedArgIndices = new List<int>();
                        for (var k = i + 1; k < ins.Count; k++)
                        {
                            if (ins[k].OpCode == OpCodes.Ldsfld && ins[k].Operand is IField mf && mf.Name == "_fm")
                                break;
                            if (ins[k].IsLdarg())
                                foldedArgIndices.Add(ins[k].GetParameterIndex());
                        }

                        if (foldedArgIndices.Count == 0)
                        {
                            if (matchingSlots.Contains(encodedSlot ^ maskVal))
                                return proxy;
                        }
                        else if (TryReadCallSiteDummyXor(module, proxy, foldedArgIndices, out var dummyXor) &&
                                 matchingSlots.Contains(encodedSlot ^ dummyXor ^ maskVal))
                        {
                            return proxy;
                        }
                    }
                }
            }
        }

        throw new InvalidOperationException($"Could not find proxy targeting '{targetMethodName}'.");
    }

    private static bool TryReadCallSiteDummyXor(
        ModuleDef module,
        MethodDef proxy,
        List<int> foldedArgIndices,
        out int dummyXor)
    {
        var totalParams = proxy.Parameters.Count;
        foreach (var t in module.GetTypes())
        {
            foreach (var m in t.Methods)
            {
                if (!m.HasBody)
                    continue;
                var ins = m.Body.Instructions;
                for (var i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode != OpCodes.Call || !ReferenceEquals(ins[i].Operand, proxy))
                        continue;

                    // RewriteCallSite pushes each proxy parameter 0..totalParams-1 immediately before Call.
                    if (i < totalParams)
                        continue;

                    var ok = true;
                    var xor = 0;
                    foreach (var argIdx in foldedArgIndices)
                    {
                        var pushInstr = ins[i - totalParams + argIdx];
                        if (!pushInstr.IsLdcI4())
                        {
                            ok = false;
                            break;
                        }
                        xor ^= pushInstr.GetLdcI4Value();
                    }

                    if (ok)
                    {
                        dummyXor = xor;
                        return true;
                    }
                }
            }
        }

        dummyXor = 0;
        return false;
    }

    private static List<int> ExtractLoadedParameterIndices(MethodDef proxy)
    {
        var instructions = proxy.Body.Instructions;
        var startIndex = 0;
        for (var i = 0; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode == OpCodes.Throw)
            {
                startIndex = i + 1;
                break;
            }
        }

        var indices = new List<int>();
        for (var i = startIndex; i < instructions.Count; i++)
        {
            var instr = instructions[i];
            // Stop at pointer table lookup / ldvirtftn / ldftn / newobj / calli so ldvirtftn's extra 'this' load isn't counted.
            if (instr.OpCode == OpCodes.Ldsfld ||
                instr.OpCode == OpCodes.Ldvirtftn ||
                instr.OpCode == OpCodes.Ldftn ||
                instr.OpCode == OpCodes.Newobj ||
                instr.OpCode == OpCodes.Calli)
            {
                break;
            }

            var idx = GetLdargIndex(instr);
            if (idx >= 0)
                indices.Add(idx);
        }
        return indices;
    }

    private static int GetLdargIndex(Instruction instr) => instr.OpCode.Code switch
    {
        Code.Ldarg_0 => 0,
        Code.Ldarg_1 => 1,
        Code.Ldarg_2 => 2,
        Code.Ldarg_3 => 3,
        Code.Ldarg_S or Code.Ldarg when instr.Operand is Parameter p => p.Index,
        _ => -1
    };

    private static void AssertLdargOrderIsNonIdentity(MethodDef proxy, int expectedRealCount)
    {
        var loaded = ExtractLoadedParameterIndices(proxy);
        loaded.Count.ShouldBe(expectedRealCount);
        var isStrictlyIncreasing = true;
        for (var i = 1; i < loaded.Count; i++)
        {
            if (loaded[i] <= loaded[i - 1])
            {
                isStrictlyIncreasing = false;
                break;
            }
        }
        isStrictlyIncreasing.ShouldBeFalse(
            $"Expected permuted parameter order for {proxy.FullName}, got [{string.Join(", ", loaded)}].");
    }

    private static void AssertLdargOrderIsIdentity(MethodDef proxy, int expectedRealCount)
    {
        var loaded = ExtractLoadedParameterIndices(proxy);
        loaded.Count.ShouldBe(expectedRealCount);
        for (var i = 0; i < loaded.Count; i++)
            loaded[i].ShouldBe(i);
    }

    private static int InvokeRunAll(string assemblyPath, string typeName)
    {
        var alc = new AssemblyLoadContext($"obf022-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(assemblyPath);
            var method = asm.GetType(typeName)!.GetMethod("RunAll", BindingFlags.Public | BindingFlags.Static)!;
            return (int)method.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion
}
