using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave2IntegrityAndMetadataTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave2d");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region OBF-016: Integrity-Bound Encryption Keys

    private const string SecretLibSource = """
        using System;
        using System.IO;
        using System.Reflection;

        public static class SecretVault
        {
            public static string GetSecretString() => "OBFY-INTEGRITY-BOUND-STRING-SECRET-7741";

            public static long GetSecretConstant()
            {
                int a = 987654321;
                long b = 0x123456789ABCDEF0L;
                double c = 3.14159265358979;
                return a + (b & 0xFFFFL) + (long)(c * 1000);
            }

            public static string GetSecretResource()
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SecretPayload.txt");
                if (stream is null)
                    return "<missing>";
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }
        """;

    private const string SecretRunnerSource = """
        using System;
        using System.IO;
        using System.Reflection;
        using System.Runtime.Loader;

        public static class SecretRunner
        {
            public static int Main(string[] args)
            {
                var mode = args[0];
                var targetPath = args[1];
                var alc = new AssemblyLoadContext("obf-run", isCollectible: true);
                Assembly asm;
                if (mode == "stream")
                {
                    using var ms = new MemoryStream(File.ReadAllBytes(targetPath));
                    asm = alc.LoadFromStream(ms);
                }
                else
                {
                    asm = alc.LoadFromAssemblyPath(targetPath);
                }

                Type? vault = null;
                foreach (var t in asm.GetTypes())
                {
                    if (t.GetMethod("GetSecretString") != null)
                    {
                        vault = t;
                        break;
                    }
                }

                if (vault is null)
                {
                    Console.WriteLine("STR=ERR:NO_TYPE");
                    Console.WriteLine("CONST=ERR:NO_TYPE");
                    Console.WriteLine("RES=ERR:NO_TYPE");
                    return 2;
                }

                Console.WriteLine("STR=" + TryInvoke(() => vault.GetMethod("GetSecretString")!.Invoke(null, null)?.ToString() ?? "<null>"));
                Console.WriteLine("CONST=" + TryInvoke(() => vault.GetMethod("GetSecretConstant")!.Invoke(null, null)?.ToString() ?? "<null>"));
                Console.WriteLine("RES=" + TryInvoke(() => vault.GetMethod("GetSecretResource")!.Invoke(null, null)?.ToString() ?? "<null>"));
                return 0;
            }

            private static string TryInvoke(Func<string> call)
            {
                try
                {
                    return call();
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                    return $"ERR:{inner.GetType().Name}:{inner.Message}";
                }
            }
        }
        """;

    private const long ExpectedConstantValue = 987654321L + (0x123456789ABCDEF0L & 0xFFFFL) + 3141L;
    private const string ExpectedStringSecret = "OBFY-INTEGRITY-BOUND-STRING-SECRET-7741";
    private const string ExpectedResourceSecret = "OBFY-INTEGRITY-BOUND-RESOURCE-SECRET-9921";

    [Fact]
    public async Task IntegrityBoundKeys_FullPipeline_RunsOnDiskAndLoadFromStream_AndWiresAllDecryptors()
    {
        var inputPath = CompileLibraryWithResource("VaultLib", SecretLibSource, "SecretPayload.txt", ExpectedResourceSecret);
        var outputPath = Path.Combine(_dir, "VaultLib.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "VaultRunner", SecretRunnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CreateIntegrityEncryptionSettings(renameSymbols: false, EncryptionAlgorithm.Aes256);
        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var obfBytes = File.ReadAllBytes(outputPath);
        var hashOffset = AssemblyHashComputer.FindHashOffset(obfBytes, out var hasBridge);
        hashOffset.ShouldBeGreaterThan(0);
        hasBridge.ShouldBeTrue();

        using (var module = ModuleDefMD.Load(obfBytes))
        {
            var antiTamper = module.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
            antiTamper.FindField("_bridge").ShouldNotBeNull();
            var unmask = antiTamper.FindMethod("UnmaskKey").ShouldNotBeNull();

            var stringDec = module.Types.Single(t => t.FullName == "Obfy.Runtime.<StringDecryptor>");
            var constDec = module.Types.Single(t => t.FullName == "Obfy.Runtime.<ConstantDecryptor>");
            var resLoader = module.Types.Single(t => t.FullName == "Obfy.Runtime.<ResourceDecryptor>");

            CallsMethod(stringDec.FindStaticConstructor()!, unmask).ShouldBeTrue();
            CallsMethod(constDec.FindStaticConstructor()!, unmask).ShouldBeTrue();
            CallsMethod(resLoader.FindStaticConstructor()!, unmask).ShouldBeTrue();
        }

        // Disk LoadFromAssemblyPath
        var (diskExit, diskOut, diskErr) = RunProcessCapture(runnerPath, $"disk \"{outputPath}\"");
        diskExit.ShouldBe(0, diskErr);
        diskOut.ShouldContain($"STR={ExpectedStringSecret}");
        diskOut.ShouldContain($"CONST={ExpectedConstantValue}");
        diskOut.ShouldContain($"RES={ExpectedResourceSecret}");

        // In-memory LoadFromStream
        var (streamExit, streamOut, streamErr) = RunProcessCapture(runnerPath, $"stream \"{outputPath}\"");
        streamExit.ShouldBe(0, streamErr);
        streamOut.ShouldContain($"STR={ExpectedStringSecret}");
        streamOut.ShouldContain($"CONST={ExpectedConstantValue}");
        streamOut.ShouldContain($"RES={ExpectedResourceSecret}");
    }

    [Fact]
    public async Task IntegrityBoundKeys_WithSymbolRenamingAndXorMode_RunsOnDiskAndLoadFromStream()
    {
        var inputPath = CompileLibraryWithResource("VaultRenamedLib", SecretLibSource, "SecretPayload.txt", ExpectedResourceSecret);
        var outputPath = Path.Combine(_dir, "VaultRenamedLib.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "VaultRenamedRunner", SecretRunnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CreateIntegrityEncryptionSettings(renameSymbols: true, EncryptionAlgorithm.Xor);
        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();
        var result = await service.ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            obfModule.Types.Any(t => string.Equals(t.Namespace?.String, "Obfy.Runtime", StringComparison.Ordinal))
                .ShouldBeFalse("SymbolRenaming should rename all internal Obfy.Runtime.* helpers.");
        }

        var (diskExit, diskOut, diskErr) = RunProcessCapture(runnerPath, $"disk \"{outputPath}\"");
        diskExit.ShouldBe(0, diskErr);
        diskOut.ShouldContain($"STR={ExpectedStringSecret}");
        diskOut.ShouldContain($"CONST={ExpectedConstantValue}");
        diskOut.ShouldContain($"RES={ExpectedResourceSecret}");

        var (streamExit, streamOut, streamErr) = RunProcessCapture(runnerPath, $"stream \"{outputPath}\"");
        streamExit.ShouldBe(0, streamErr);
        streamOut.ShouldContain($"STR={ExpectedStringSecret}");
        streamOut.ShouldContain($"CONST={ExpectedConstantValue}");
        streamOut.ShouldContain($"RES={ExpectedResourceSecret}");
    }

    [Fact]
    public async Task IntegrityBoundKeys_BypassVerifyWithRet_LeavesBridgeNullAndBreaksAllDecryptors()
    {
        var inputPath = CompileLibraryWithResource("BypassRetLib", SecretLibSource, "SecretPayload.txt", ExpectedResourceSecret);
        var outputPath = Path.Combine(_dir, "BypassRetLib.obf.dll");
        var patchedPath = Path.Combine(_dir, "BypassRetLib.ret-patched.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "BypassRetRunner", SecretRunnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CreateIntegrityEncryptionSettings(renameSymbols: false, EncryptionAlgorithm.Aes256);
        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var bytes = File.ReadAllBytes(outputPath);
        int verifyIlStartOffset;
        using (var module = ModuleDefMD.Load(bytes))
        {
            var verify = module.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>").FindMethod("Verify")!;
            verifyIlStartOffset = GetMethodIlStartFileOffset(module, bytes, verify);
        }

        // Attacker replaces the very first instruction of Verify() with 1-byte IL `ret` (0x2A).
        bytes[verifyIlStartOffset] = 0x2A;
        File.WriteAllBytes(patchedPath, bytes);

        using (var patchedModule = ModuleDefMD.Load(patchedPath))
        {
            var verify = patchedModule.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>").FindMethod("Verify")!;
            verify.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Ret);
        }

        var (exit, stdout, stderr) = RunProcessCapture(runnerPath, $"disk \"{patchedPath}\"");
        exit.ShouldBe(0, stderr);
        stdout.ShouldNotContain($"STR={ExpectedStringSecret}");
        stdout.ShouldNotContain($"CONST={ExpectedConstantValue}");
        stdout.ShouldNotContain($"RES={ExpectedResourceSecret}");
    }

    [Fact]
    public async Task IntegrityBoundKeys_BypassHashComparisonOnTamperedPe_ComputesWrongBridgeAndBreaksAllDecryptors()
    {
        var inputPath = CompileLibraryWithResource("BypassBranchLib", SecretLibSource, "SecretPayload.txt", ExpectedResourceSecret);
        var outputPath = Path.Combine(_dir, "BypassBranchLib.obf.dll");
        var patchedPath = Path.Combine(_dir, "BypassBranchLib.branch-patched.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "BypassBranchRunner", SecretRunnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CreateIntegrityEncryptionSettings(renameSymbols: false, EncryptionAlgorithm.Aes256);
        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var bytes = File.ReadAllBytes(outputPath);
        using (var module = ModuleDefMD.Load(bytes))
        {
            var verify = module.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>").FindMethod("Verify")!;
            var ilStart = GetMethodIlStartFileOffset(module, bytes, verify);

            // Locate the Bne_Un / Bne_Un_S inside Verify()'s SHA-256 comparison loop:
            //   ldelem.u1 ; ldloc stored ; ldloc i ; ldelem.u1 ; bne.un(.s) exitLabel
            var instrs = verify.Body.Instructions;
            Instruction? branch = null;
            for (var i = 4; i < instrs.Count; i++)
            {
                if ((instrs[i].OpCode == OpCodes.Bne_Un || instrs[i].OpCode == OpCodes.Bne_Un_S) &&
                    instrs[i - 1].OpCode == OpCodes.Ldelem_U1 &&
                    instrs[i - 2].IsLdloc() &&
                    instrs[i - 3].IsLdloc() &&
                    instrs[i - 4].OpCode == OpCodes.Ldelem_U1)
                {
                    branch = instrs[i];
                    break;
                }
            }

            branch.ShouldNotBeNull();
            var patchLen = branch!.GetSize();
            patchLen.ShouldBeGreaterThanOrEqualTo(2);
            var branchOffset = ilStart + (int)branch.Offset;

            // Replace conditional branch (which pops 2 uint8 values) with `pop; pop; nop*` so Verify()
            // does NOT FailFast and instead derives _bridge from the tampered PE's wrong actualHash.
            bytes[branchOffset] = 0x26; // pop
            bytes[branchOffset + 1] = 0x26; // pop
            for (var i = 2; i < patchLen; i++)
                bytes[branchOffset + i] = 0x00; // nop
        }

        File.WriteAllBytes(patchedPath, bytes);

        var (exit, stdout, stderr) = RunProcessCapture(runnerPath, $"disk \"{patchedPath}\"");
        exit.ShouldBe(0, stderr);
        stdout.ShouldNotContain($"STR={ExpectedStringSecret}");
        stdout.ShouldNotContain($"CONST={ExpectedConstantValue}");
        stdout.ShouldNotContain($"RES={ExpectedResourceSecret}");
    }

    #endregion

    #region OBF-031: GenericParam Renaming, Granular XAML Preservation, Metadata Removal

    [Fact]
    public async Task SymbolRenaming_GenericParameters_RenamedOnInternal_PreservedOnPublicWhenConfigured_AndExecutes()
    {
        const string source = """
            using System;

            public class PublicContainer<TPublicItem>
            {
                private readonly TPublicItem _item;

                public PublicContainer(TPublicItem item) => _item = item;

                public TPublicOut MapPublic<TPublicOut>(Func<TPublicItem, TPublicOut> map) =>
                    PrivateEcho(map(_item));

                private TPrivateEcho PrivateEcho<TPrivateEcho>(TPrivateEcho value) => value;
            }

            internal sealed class InternalSecretBox<TSecretKey, TSecretValue>
            {
                internal TSecretOut Transform<TSecretOut, TSeed>(
                    TSecretKey key,
                    TSecretValue val,
                    TSeed seed,
                    Func<TSecretKey, TSecretValue, TSeed, TSecretOut> combiner) =>
                    PrivatePassThrough(combiner(key, val, seed));

                private static TLocalEcho PrivatePassThrough<TLocalEcho>(TLocalEcho value) => value;
            }

            public static class GenericRunner
            {
                public static string Run()
                {
                    var pub = new PublicContainer<string>("alpha").MapPublic<int>(s => s.Length);
                    var box = new InternalSecretBox<string, int>();
                    var combined = box.Transform<string, char>("k", pub, ':', (k, v, sep) => $"{k}{sep}{v}");
                    return combined;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "GenericParamsLib", source);
        var preservePublicOut = Path.Combine(_dir, "GenericParamsLib.preserve.dll");
        var aggressiveOut = Path.Combine(_dir, "GenericParamsLib.aggressive.dll");

        // Case 1: PreservePublicApi = true
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.RenameParameters = true;
            settings.SymbolRenaming.PreservePublicApi = true;

            var res = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            res.Success.ShouldBeTrue(res.ErrorMessage);
            module.Write(preservePublicOut);
        }

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(preservePublicOut)))
        {
            var pubType = module.Types.Single(t => t.Name == "PublicContainer`1");
            pubType.GenericParameters.Select(gp => gp.Name.String).ShouldBe(["TPublicItem"]);

            var pubMethod = pubType.Methods.Single(m => m.Name == "MapPublic");
            pubMethod.GenericParameters.Select(gp => gp.Name.String).ShouldBe(["TPublicOut"]);

            var privOnPub = pubType.Methods.Single(m => m.IsPrivate && m.HasGenericParameters);
            privOnPub.GenericParameters[0].Name.String.ShouldNotBe("TPrivateEcho");

            var internalBox = module.Types.Single(t => t.HasGenericParameters && t.Name != "PublicContainer`1");
            internalBox.GenericParameters.Count.ShouldBe(2);
            internalBox.GenericParameters.Select(gp => gp.Name.String).ShouldNotContain("TSecretKey");
            internalBox.GenericParameters.Select(gp => gp.Name.String).ShouldNotContain("TSecretValue");

            var transform = internalBox.Methods.Single(m => m.HasGenericParameters && !m.IsPrivate);
            transform.GenericParameters.Select(gp => gp.Name.String).ShouldNotContain("TSecretOut");
            transform.GenericParameters.Select(gp => gp.Name.String).ShouldNotContain("TSeed");

            var privHelper = internalBox.Methods.Single(m => m.HasGenericParameters && m.IsPrivate);
            privHelper.GenericParameters[0].Name.String.ShouldNotBe("TLocalEcho");
        }

        // Case 2: PreservePublicApi = false
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.RenameParameters = true;
            settings.SymbolRenaming.PreservePublicApi = false;

            var res = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            res.Success.ShouldBeTrue(res.ErrorMessage);
            module.Write(aggressiveOut);
        }

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(aggressiveOut)))
        {
            var runner = module.Types.Single(t =>
                t.IsPublic && t.IsAbstract && t.IsSealed && !t.HasGenericParameters &&
                t.Methods.Any(m => !m.IsConstructor && m.Parameters.Count == 0 && m.ReturnType.FullName == "System.String"));
            var genericTypes = module.Types.Where(t => !t.IsGlobalModuleType && t != runner && t.HasGenericParameters).ToList();
            genericTypes.Count.ShouldBe(2);
            foreach (var t in genericTypes)
            {
                t.GenericParameters.Select(gp => gp.Name.String)
                    .ShouldAllBe(n => n != "TPublicItem" && n != "TSecretKey" && n != "TSecretValue");
                foreach (var m in t.Methods.Where(m => m.HasGenericParameters))
                {
                    m.GenericParameters.Select(gp => gp.Name.String)
                        .ShouldAllBe(n => n != "TPublicOut" && n != "TPrivateEcho" && n != "TSecretOut" && n != "TSeed" && n != "TLocalEcho");
                }
            }
        }

        InvokeStaticString(preservePublicOut, "GenericRunner", "Run").ShouldBe("k:5");
        InvokeStaticZeroArgString(aggressiveOut).ShouldBe("k:5");
    }

    [Fact]
    public async Task SymbolRenaming_PreserveXaml_PreservesTypeNamespaceAndBindables_WhileRenamingPrivateFieldsAndHelpers()
    {
        const string source = """
            using System;

            namespace MyApp.Views
            {
                public class SecretView
                {
                    private string _privateSecretField = "hidden-xaml-secret";
                    public string PublicTokenField = "public-token";

                    public string BoundTitle { get; set; } = "Title";
                    private string PrivateProp { get; set; } = "PrivatePropVal";

                    public event EventHandler? Submitted;

                    public string PublicEvaluate() => PrivateComputeSecret() + ":" + PrivateProp;

                    private string PrivateComputeSecret() => _privateSecretField;

                    private void OnButtonClicked(object? sender, EventArgs e)
                    {
                        Submitted?.Invoke(sender, e);
                    }
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "XamlGranularLib", source);
        var outputPath = Path.Combine(_dir, "XamlGranularLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameNamespaces = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.RenameFields = true;
            settings.SymbolRenaming.RenameProperties = true;
            settings.SymbolRenaming.RenameEvents = true;
            settings.SymbolRenaming.PreservePublicApi = false;
            settings.SymbolRenaming.PreserveXaml = true;

            var context = PipelineContext.ForAssembly(module, settings);
            context.XamlExcludedTypes.Add("MyApp.Views.SecretView");

            var res = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(context);
            res.Success.ShouldBeTrue(res.ErrorMessage);
            module.Write(outputPath);
        }

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var viewType = module.Types.Single(t => t.FullName == "MyApp.Views.SecretView");
            viewType.Namespace.String.ShouldBe("MyApp.Views");
            viewType.Name.String.ShouldBe("SecretView");

            // Bindable / non-private / event-handler surface stays intact.
            viewType.Properties.Any(p => p.Name == "BoundTitle").ShouldBeTrue();
            viewType.Events.Any(e => e.Name == "Submitted").ShouldBeTrue();
            viewType.Fields.Any(f => f.Name == "PublicTokenField").ShouldBeTrue();
            viewType.Methods.Any(m => m.Name == "PublicEvaluate").ShouldBeTrue();
            viewType.Methods.Any(m => m.Name == "OnButtonClicked").ShouldBeTrue();

            // Private fields and private non-event-handler methods & private-only properties ARE renamed.
            viewType.Fields.Any(f => f.Name == "_privateSecretField").ShouldBeFalse();
            viewType.Methods.Any(m => m.Name == "PrivateComputeSecret").ShouldBeFalse();
            viewType.Properties.Any(p => p.Name == "PrivateProp").ShouldBeFalse();
        }

        var alc = new AssemblyLoadContext("xaml-granular", isCollectible: true);
        try
        {
            using var fs = new MemoryStream(File.ReadAllBytes(outputPath));
            var asm = alc.LoadFromStream(fs);
            var type = asm.GetType("MyApp.Views.SecretView")!;
            var instance = Activator.CreateInstance(type)!;
            var actual = (string)type.GetMethod("PublicEvaluate")!.Invoke(instance, null)!;
            actual.ShouldBe("hidden-xaml-secret:PrivatePropVal");
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task MetadataRemoval_StripsAsyncIteratorDebuggerAndGeneratedCodeAttributes()
    {
        const string source = """
            using System;
            using System.CodeDom.Compiler;
            using System.Collections.Generic;
            using System.Diagnostics;
            using System.Threading.Tasks;

            [DebuggerTypeProxy(typeof(object))]
            [DebuggerVisualizer("CustomVisualizer")]
            [GeneratedCode("TestGenerator", "1.2.3.4")]
            public class CompilerMarkedSamples
            {
                public static async Task<int> ComputeAsync()
                {
                    await Task.Yield();
                    return 42;
                }

                public static IEnumerable<int> YieldItems()
                {
                    yield return 10;
                    yield return 32;
                }

                public static async IAsyncEnumerable<int> YieldAsyncItems()
                {
                    await Task.Yield();
                    yield return 11;
                    yield return 31;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "MetadataAttrLib", source);
        var outputPath = Path.Combine(_dir, "MetadataAttrLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.Metadata.RemoveAttributes = true;
            var res = await new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            res.Success.ShouldBeTrue(res.ErrorMessage);
            module.Write(outputPath);
        }

        string[] forbidden =
        [
            "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
            "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
            "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
            "System.Diagnostics.DebuggerTypeProxyAttribute",
            "System.Diagnostics.DebuggerVisualizerAttribute",
            "System.CodeDom.Compiler.GeneratedCodeAttribute"
        ];

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var sampleType = module.Types.Single(t => t.FullName == "CompilerMarkedSamples");
            var allAttrNames = new List<string>();
            foreach (var ca in sampleType.CustomAttributes)
                allAttrNames.Add(ca.AttributeType.FullName);
            foreach (var m in sampleType.Methods)
                foreach (var ca in m.CustomAttributes)
                    allAttrNames.Add(ca.AttributeType.FullName);

            foreach (var f in forbidden)
                allAttrNames.ShouldNotContain(f);
        }

        var alc = new AssemblyLoadContext("meta-exec", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(File.ReadAllBytes(outputPath));
            var asm = alc.LoadFromStream(ms);
            var t = asm.GetType("CompilerMarkedSamples")!;
            var asyncVal = await (Task<int>)t.GetMethod("ComputeAsync")!.Invoke(null, null)!;
            asyncVal.ShouldBe(42);
            var yielded = ((IEnumerable<int>)t.GetMethod("YieldItems")!.Invoke(null, null)!).Sum();
            yielded.ShouldBe(42);

            var asyncEnumerable = (IAsyncEnumerable<int>)t.GetMethod("YieldAsyncItems")!.Invoke(null, null)!;
            var asyncSum = 0;
            await foreach (var item in asyncEnumerable)
                asyncSum += item;
            asyncSum.ShouldBe(42);
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region OBF-015: ProtectedInputGuard Structural Re-Obfuscation Detection

    public static IEnumerable<object[]> StructuralProtections()
    {
        yield return [new Action<ObfySettings>(s => s.Protection.AntiTamper.Enabled = true)];
        yield return [new Action<ObfySettings>(s => s.Protection.MethodEncryption = true)];
        yield return [new Action<ObfySettings>(s => s.ResourceEncryption.Enabled = true)];
        yield return [new Action<ObfySettings>(s => s.StringEncryption.Enabled = true)];
        yield return [new Action<ObfySettings>(s => s.ConstantEncryption.Enabled = true)];
        yield return [new Action<ObfySettings>(s => s.Virtualization.Enabled = true)];
    }

    [Theory]
    [MemberData(nameof(StructuralProtections))]
    public async Task ProtectedInputGuard_DetectsRenamedProtectedAssemblies_ByStructuralMarkers(
        Action<ObfySettings> enableProtection)
    {
        var inputPath = CompileLibraryWithResource("GuardTargetLib", SecretLibSource, "SecretPayload.txt", ExpectedResourceSecret);
        var protectedPath = Path.Combine(_dir, $"GuardTarget.{Guid.NewGuid():N}.obf.dll");
        var secondOutPath = Path.Combine(_dir, $"GuardTarget.{Guid.NewGuid():N}.second.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.PreservePublicApi = false;
        enableProtection(settings);

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var first = await service.ObfuscateAsync(inputPath, protectedPath, settings);
        first.Success.ShouldBeTrue(first.ErrorMessage);

        // Confirm SymbolRenaming renamed Obfy.Runtime.* helper types away so name-based matching alone misses them.
        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(protectedPath)))
        {
            obfModule.Types.Any(t => string.Equals(t.Namespace?.String, "Obfy.Runtime", StringComparison.Ordinal))
                .ShouldBeFalse("SymbolRenaming should have moved helpers out of Obfy.Runtime.*");

            ProtectedInputGuard.ContainsInjectedHelpers(obfModule).ShouldBeTrue();
        }

        // Running Obfy a second time against the already-protected output must fail cleanly.
        var second = await service.ObfuscateAsync(protectedPath, secondOutPath, settings);
        second.Success.ShouldBeFalse();
        second.ErrorMessage.ShouldNotBeNull().ShouldContain("already protected");
    }

    [Fact]
    public async Task ProtectedInputGuard_DoesNotFlagWatermarkOnlyModule_WhenRenamed()
    {
        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "WatermarkOnlyLib", """
            public static class Sample
            {
                public static int Value() => 7;
            }
            """);
        var outPath = Path.Combine(_dir, "WatermarkOnlyLib.obf.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Watermark.Enabled = true;
        settings.Watermark.Id = "Test";
        settings.SymbolRenaming.Enabled = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var res = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outPath, settings);
        res.Success.ShouldBeTrue(res.ErrorMessage);

        using var module = ModuleDefMD.Load(File.ReadAllBytes(outPath));
        ProtectedInputGuard.ContainsInjectedHelpers(module).ShouldBeFalse();
    }

    [Fact]
    public async Task ProtectedInputGuard_DetectsRenamedDependencyEmbedding_AndReturnsFalseOnObfyCore()
    {
        var depPath = CoreServicesTestSupport.CompileLibrary(_dir, "GuardSiblingDep", """
            public static class GuardSibling
            {
                public static string Greet() => "from-dep";
            }
            """);
        var appPath = CoreServicesTestSupport.CompileLibrary(_dir, "GuardHostApp", """
            public static class GuardHost
            {
                public static string Run() => GuardSibling.Greet();
            }
            """, depPath);
        var protectedPath = Path.Combine(_dir, "GuardHostApp.obf.dll");
        var secondPath = Path.Combine(_dir, "GuardHostApp.second.dll");

        var settings = CoreServicesTestSupport.AllOff();
        settings.DependencyEmbedding.Enabled = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.PreservePublicApi = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var service = container.Resolve<IObfuscationService>();

        var first = await service.ObfuscateAsync(appPath, protectedPath, settings);
        first.Success.ShouldBeTrue(first.ErrorMessage);

        using (var obfModule = ModuleDefMD.Load(File.ReadAllBytes(protectedPath)))
        {
            obfModule.Types.Any(t => string.Equals(t.Namespace?.String, "Obfy.Runtime", StringComparison.Ordinal))
                .ShouldBeFalse();
            ProtectedInputGuard.ContainsInjectedHelpers(obfModule).ShouldBeTrue();
        }

        var second = await service.ObfuscateAsync(protectedPath, secondPath, settings);
        second.Success.ShouldBeFalse();
        second.ErrorMessage.ShouldNotBeNull().ShouldContain("already protected");

        // Zero false positives on Obfy.Core.dll itself.
        var corePath = typeof(ProtectedInputGuard).Assembly.Location;
        using var coreModule = ModuleDefMD.Load(File.ReadAllBytes(corePath));
        ProtectedInputGuard.ContainsInjectedHelpers(coreModule).ShouldBeFalse();
    }

    [Fact]
    public async Task IntegrityBoundKeys_CheckEntryPointOnly_WithProgramCctor_PassesUntamperedAndFailsOnVerifyRetPatch()
    {
        const string bootSource = """
            using System;

            public static class Program
            {
                private static readonly string BootSecret = "OBFY-BOOT-CCTOR-STRING-9941";
                private static readonly int BootConstant = 135792468;

                public static int Main()
                {
                    Console.WriteLine("LOC=" + typeof(Program).Assembly.Location);
                    Console.WriteLine("BOOT_STR=" + BootSecret);
                    Console.WriteLine("BOOT_CONST=" + BootConstant);
                    return 0;
                }
            }
            """;

        var inputDir = Path.Combine(_dir, "cctor-in");
        var obfDir = Path.Combine(_dir, "cctor-obf");
        var patchedDir = Path.Combine(_dir, "cctor-patched");
        Directory.CreateDirectory(obfDir);
        Directory.CreateDirectory(patchedDir);

        var inputPath = CoreServicesTestSupport.CompileExe(inputDir, "CctorBeforeMainApp", bootSource);
        var outputPath = Path.Combine(obfDir, "CctorBeforeMainApp.exe");
        var patchedPath = Path.Combine(patchedDir, "CctorBeforeMainApp.exe");

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = false;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = EncryptionAlgorithm.Xor;
        settings.ConstantEncryption.Enabled = true;
        settings.ConstantEncryption.Algorithm = EncryptionAlgorithm.Xor;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(0);
        WriteRuntimeConfig(outputPath);

        var (okExit, okOut, okErr) = RunProcessCapture(outputPath, string.Empty);
        okExit.ShouldBe(0, okErr);
        var actualLoc = okOut
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Single(l => l.StartsWith("LOC=", StringComparison.Ordinal))["LOC=".Length..];
        PathIdentity.SameFile(actualLoc, outputPath).ShouldBeTrue($"Expected {actualLoc} to match {outputPath}");
        okOut.ShouldContain("BOOT_STR=OBFY-BOOT-CCTOR-STRING-9941");
        okOut.ShouldContain("BOOT_CONST=135792468");

        var bytes = File.ReadAllBytes(outputPath);
        int verifyStartOffset;
        using (var module = ModuleDefMD.Load(bytes))
        {
            var antiTamper = module.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
            var verify = antiTamper.FindMethod("Verify")!;
            var unmask = antiTamper.FindMethod("UnmaskKey")!;
            var stringDec = module.Types.Single(t => t.FullName == "Obfy.Runtime.<StringDecryptor>");
            var constDec = module.Types.Single(t => t.FullName == "Obfy.Runtime.<ConstantDecryptor>");
            CallsMethod(stringDec.FindStaticConstructor()!, unmask).ShouldBeTrue();
            CallsMethod(constDec.FindStaticConstructor()!, unmask).ShouldBeTrue();
            verifyStartOffset = GetMethodIlStartFileOffset(module, bytes, verify);
        }

        // Replace Verify() first instruction with 1-byte `ret` (0x2A).
        bytes[verifyStartOffset] = 0x2A;
        File.WriteAllBytes(patchedPath, bytes);
        WriteRuntimeConfig(patchedPath);

        using (var patchedModule = ModuleDefMD.Load(patchedPath))
        {
            var verify = patchedModule.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>").FindMethod("Verify")!;
            verify.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Ret);
        }

        var (_, patchedOut, _) = RunProcessCapture(patchedPath, string.Empty);
        patchedOut.ShouldNotContain("BOOT_STR=OBFY-BOOT-CCTOR-STRING-9941");
        patchedOut.ShouldNotContain("BOOT_CONST=135792468");
    }

    [Fact]
    public async Task AntiTamper_BridgeAndVerifiedFields_EmitVolatilePrefixesBeforeAllReadsAndWrites()
    {
        var inputPath = CompileLibraryWithResource("VolatileCheckLib", SecretLibSource, "SecretPayload.txt", ExpectedResourceSecret);
        var outputPath = Path.Combine(_dir, "VolatileCheckLib.obf.dll");

        var settings = CreateIntegrityEncryptionSettings(renameSymbols: false, EncryptionAlgorithm.Aes256);
        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath));
        var antiTamper = module.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
        var verifiedField = antiTamper.FindField("_v").ShouldNotBeNull();
        var bridgeField = antiTamper.FindField("_bridge").ShouldNotBeNull();
        var verify = antiTamper.FindMethod("Verify").ShouldNotBeNull();
        var unmask = antiTamper.FindMethod("UnmaskKey").ShouldNotBeNull();

        AssertVolatileFieldAccesses(verify, verifiedField, bridgeField);
        AssertVolatileFieldAccesses(unmask, verifiedField, bridgeField);

        static void AssertVolatileFieldAccesses(MethodDef method, FieldDef verifiedField, FieldDef bridgeField)
        {
            var instrs = method.Body.Instructions;
            var matched = 0;
            for (var i = 0; i < instrs.Count; i++)
            {
                var instr = instrs[i];
                if ((instr.OpCode == OpCodes.Ldsfld || instr.OpCode == OpCodes.Stsfld) &&
                    instr.Operand is IField field &&
                    (ReferenceEquals(field, verifiedField) || ReferenceEquals(field, bridgeField)))
                {
                    matched++;
                    i.ShouldBeGreaterThan(0);
                    instrs[i - 1].OpCode.ShouldBe(OpCodes.Volatile,
                        $"Expected OpCodes.Volatile immediately before {instr.OpCode} {field.Name} in {method.Name}.");

                    // Ensure no branch target lands directly on the post-prefix ldsfld/stsfld instruction.
                    foreach (var other in instrs)
                    {
                        if (other.Operand is Instruction target)
                            ReferenceEquals(target, instr).ShouldBeFalse();
                    }
                }
            }

            matched.ShouldBeGreaterThan(0);
        }
    }

    [Fact]
    public async Task IntegrityBoundKeys_WithBridgeAndSimulatedAuthenticodeTrailer_PassesOnDisk()
    {
        var inputPath = CompileLibraryWithResource("BridgeAuthLib", SecretLibSource, "SecretPayload.txt", ExpectedResourceSecret);
        var outputPath = Path.Combine(_dir, "BridgeAuthLib.obf.dll");
        var signedPath = Path.Combine(_dir, "BridgeAuthLib.signed.dll");
        var tamperedPath = Path.Combine(_dir, "BridgeAuthLib.signed-tampered.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "BridgeAuthRunner", SecretRunnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CreateIntegrityEncryptionSettings(renameSymbols: false, EncryptionAlgorithm.Aes256);
        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var baselineBytes = File.ReadAllBytes(outputPath);
        var hashOffset = AssemblyHashComputer.FindHashOffset(baselineBytes, out var hasBridge);
        hashOffset.ShouldBeGreaterThan(0);
        hasBridge.ShouldBeTrue();
        var storedHash = baselineBytes.AsSpan(hashOffset, AssemblyHashComputer.HashSize).ToArray();

        // Simulate Authenticode trailer: 64-byte cert at EOF + non-zero CheckSum + DataDirectory[4].
        var certSize = 64u;
        var certOffset = (uint)baselineBytes.Length;
        var trailer = new byte[certSize];
        new Random(123).NextBytes(trailer);
        var signedBytes = baselineBytes.Concat(trailer).ToArray();

        var lfanew = BinaryPrimitives.ReadInt32LittleEndian(signedBytes.AsSpan(0x3C));
        var opt = lfanew + 24;
        var peMagic = BinaryPrimitives.ReadUInt16LittleEndian(signedBytes.AsSpan(opt));
        var dd = peMagic == 0x20B ? opt + 112 : opt + 96;
        BinaryPrimitives.WriteUInt32LittleEndian(signedBytes.AsSpan(opt + 64), 0xCAFEBABEu);
        BinaryPrimitives.WriteUInt32LittleEndian(signedBytes.AsSpan(dd + 32), certOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(signedBytes.AsSpan(dd + 36), certSize);

        AssemblyHashComputer.ComputeIntegrityHash(signedBytes, hashOffset, hasBridge: true).ShouldBe(storedHash);
        File.WriteAllBytes(signedPath, signedBytes);

        var (signedExit, signedOut, signedErr) = RunProcessCapture(runnerPath, $"disk \"{signedPath}\"");
        signedExit.ShouldBe(0, signedErr);
        signedOut.ShouldContain($"STR={ExpectedStringSecret}");
        signedOut.ShouldContain($"CONST={ExpectedConstantValue}");
        signedOut.ShouldContain($"RES={ExpectedResourceSecret}");

        // Tampering with a code/metadata byte inside the PE sections must still fail on disk.
        var sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(signedBytes.AsSpan(lfanew + 20));
        var sectionStart = opt + sizeOfOptional;
        var textRawPtr = (int)BinaryPrimitives.ReadUInt32LittleEndian(signedBytes.AsSpan(sectionStart + 20));
        var tamperedBytes = signedBytes.ToArray();
        tamperedBytes[textRawPtr + 16] ^= 0xFF;
        File.WriteAllBytes(tamperedPath, tamperedBytes);

        var (tamperExit, tamperOut, _) = RunProcessCapture(runnerPath, $"disk \"{tamperedPath}\"");
        (tamperExit != 0 || !tamperOut.Contains($"STR={ExpectedStringSecret}", StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Fact]
    public async Task SymbolRenaming_NestedGenericTypes_NoSequentialCollisionAndConsistentInheritedOrdinals()
    {
        const string source = """
            public class Outer<a>
            {
                internal class Inner<TSecret>
                {
                    public static string Combine(a first, TSecret second) => $"{first}:{second}";
                }

                public static string Invoke(a first, int second) => Inner<int>.Combine(first, second);
            }

            internal class InternalOuter<TOuter>
            {
                internal class InternalInner<TInner>
                {
                    public static string Combine(TOuter first, TInner second) => $"{first}/{second}";
                }
            }

            public static class NestedGenericEntry
            {
                public static string Run() =>
                    Outer<string>.Invoke("pub", 7) + "|" +
                    InternalOuter<string>.InternalInner<int>.Combine("int", 9);
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "NestedGenericLib", source);
        var outputPath = Path.Combine(_dir, "NestedGenericLib.obf.dll");

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.Mode = NamingMode.Sequential;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.RenameParameters = true;
            settings.SymbolRenaming.PreservePublicApi = true;

            var res = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            res.Success.ShouldBeTrue(res.ErrorMessage);
            module.Write(outputPath);
        }

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(outputPath)))
        {
            var outer = module.Types.Single(t => t.Name == "Outer`1");
            outer.GenericParameters.Select(gp => gp.Name.String).ShouldBe(["a"]);

            var inner = outer.NestedTypes.Single();
            var innerNames = inner.GenericParameters.Select(gp => gp.Name.String).ToList();
            innerNames.Count.ShouldBe(2);
            innerNames[0].ShouldBe("a");
            innerNames[1].ShouldNotBe("a");
            innerNames[1].ShouldNotBe("TSecret");
            innerNames.Distinct(StringComparer.Ordinal).Count().ShouldBe(2);

            var intOuter = module.GetTypes().Single(t =>
                !t.IsPublic && t.DeclaringType is null && t.HasGenericParameters);
            intOuter.GenericParameters.Count.ShouldBe(1);
            intOuter.GenericParameters[0].Name.String.ShouldNotBe("TOuter");

            var intInner = intOuter.NestedTypes.Single();
            var intInnerNames = intInner.GenericParameters.Select(gp => gp.Name.String).ToList();
            intInnerNames.Count.ShouldBe(2);
            intInnerNames[0].ShouldBe(intOuter.GenericParameters[0].Name.String);
            intInnerNames[1].ShouldNotBe(intInnerNames[0]);
            intInnerNames[1].ShouldNotBe("TInner");
        }

        InvokeStaticString(outputPath, "NestedGenericEntry", "Run").ShouldBe("pub:7|int/9");
    }

    [Fact]
    public async Task SymbolRenaming_PreserveXaml_PreservesAllAccessEventHandlers_AndFalseIgnoresContextHints()
    {
        const string source = """
            using System;
            using System.ComponentModel;

            namespace MyApp.Views
            {
                public class BindablePanel : INotifyPropertyChanged
                {
                    public event PropertyChangedEventHandler? PropertyChanged;

                    public string Header { get; set; } = "Header";

                    private void OnPrivateClick(object? sender, EventArgs e) { }
                    internal void OnInternalClick(object? sender, EventArgs e) { }
                    public void OnPublicClick(object? sender, EventArgs e) { }
                    internal string InternalHelper() => Header;
                    private void RaiseChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Header)));
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "XamlAccessLib", source);
        var preservedOut = Path.Combine(_dir, "XamlAccessLib.preserved.dll");
        var disabledOut = Path.Combine(_dir, "XamlAccessLib.disabled.dll");

        // PreserveXaml = true, PreservePublicApi = false: all event handlers preserved regardless of accessibility.
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameNamespaces = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.PreservePublicApi = false;
            settings.SymbolRenaming.PreserveXaml = true;

            var res = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
            res.Success.ShouldBeTrue(res.ErrorMessage);
            module.Write(preservedOut);
        }

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(preservedOut)))
        {
            var panel = module.Types.Single(t => !t.IsGlobalModuleType);
            panel.Methods.Any(m => m.Name == "OnPrivateClick").ShouldBeTrue();
            panel.Methods.Any(m => m.Name == "OnInternalClick").ShouldBeTrue();
            panel.Methods.Any(m => m.Name == "OnPublicClick").ShouldBeTrue();
            panel.Methods.Any(m => m.Name == "InternalHelper").ShouldBeFalse();
            panel.Methods.Any(m => m.Name == "RaiseChanged").ShouldBeFalse();
        }

        // PreserveXaml = false, PreservePublicApi = false: context.XamlExcludedTypes must be ignored.
        using (var module = ModuleDefMD.Load(File.ReadAllBytes(inputPath)))
        {
            var settings = CoreServicesTestSupport.AllOff();
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameNamespaces = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.RenameProperties = true;
            settings.SymbolRenaming.RenameEvents = true;
            settings.SymbolRenaming.PreservePublicApi = false;
            settings.SymbolRenaming.PreserveXaml = false;

            var context = PipelineContext.ForAssembly(module, settings);
            context.XamlExcludedTypes.Add("MyApp.Views.BindablePanel");

            var res = await new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance)
                .ObfuscateAsync(context);
            res.Success.ShouldBeTrue(res.ErrorMessage);
            module.Write(disabledOut);
        }

        using (var module = ModuleDefMD.Load(File.ReadAllBytes(disabledOut)))
        {
            module.Types.Any(t => t.FullName == "MyApp.Views.BindablePanel").ShouldBeFalse();
            var panel = module.Types.Single(t => !t.IsGlobalModuleType);
            panel.Namespace.String.ShouldNotBe("MyApp.Views");
            panel.Properties.Any(p => p.Name == "Header").ShouldBeFalse();
            panel.Methods.Any(m => m.Name == "OnPrivateClick").ShouldBeFalse();
            panel.Methods.Any(m => m.Name == "OnInternalClick").ShouldBeFalse();
            panel.Methods.Any(m => m.Name == "OnPublicClick").ShouldBeFalse();
        }
    }

    #endregion

    #region Helpers

    private static ObfySettings CreateIntegrityEncryptionSettings(bool renameSymbols, EncryptionAlgorithm strAlgorithm)
    {
        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.StringEncryption.Enabled = true;
        settings.StringEncryption.Algorithm = strAlgorithm;
        settings.ConstantEncryption.Enabled = true;
        settings.ResourceEncryption.Enabled = true;
        if (renameSymbols)
        {
            settings.SymbolRenaming.Enabled = true;
            settings.SymbolRenaming.RenameTypes = true;
            settings.SymbolRenaming.RenameMethods = true;
            settings.SymbolRenaming.RenameFields = true;
            settings.SymbolRenaming.RenameNamespaces = true;
            settings.SymbolRenaming.RenameParameters = true;
            settings.SymbolRenaming.PreservePublicApi = true;
        }
        return settings;
    }

    private string CompileLibraryWithResource(string assemblyName, string source, string resourceName, string resourceContent)
    {
        Directory.CreateDirectory(_dir);
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var payloadBytes = Encoding.UTF8.GetBytes(resourceContent);
        var resource = new ResourceDescription(resourceName, () => new MemoryStream(payloadBytes), isPublic: true);

        var path = Path.Combine(_dir, assemblyName + ".dll");
        var emit = compilation.Emit(path, manifestResources: [resource]);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static bool CallsMethod(MethodDef caller, MethodDef target) =>
        caller.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call &&
            i.Operand is IMethod m &&
            m.Name == target.Name &&
            m.DeclaringType?.FullName == target.DeclaringType?.FullName);

    private static int GetMethodIlStartFileOffset(ModuleDefMD module, byte[] peBytes, MethodDef method)
    {
        var rvaOffset = (int)module.Metadata.PEImage.ToFileOffset(method.RVA);
        var flags = peBytes[rvaOffset];
        var headerBytes = (flags & 0x03) == 0x03 ? ((peBytes[rvaOffset + 1] >> 4) * 4) : 1;
        return rvaOffset + headerBytes;
    }

    private static string InvokeStaticString(string assemblyPath, string typeName, string methodName)
    {
        var alc = new AssemblyLoadContext("inv", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(File.ReadAllBytes(assemblyPath));
            var asm = alc.LoadFromStream(ms);
            return (string)asm.GetType(typeName)!.GetMethod(methodName)!.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    private static string InvokeStaticZeroArgString(string assemblyPath)
    {
        var alc = new AssemblyLoadContext("inv-any", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(File.ReadAllBytes(assemblyPath));
            var asm = alc.LoadFromStream(ms);
            var method = asm.GetTypes()
                .Where(t => t.IsAbstract && t.IsSealed && !t.ContainsGenericParameters)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                .Single(m => !m.IsSpecialName && m.GetParameters().Length == 0 && m.ReturnType == typeof(string));
            return (string)method.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void WriteRuntimeConfig(string exePath)
    {
        var configPath = Path.ChangeExtension(exePath, ".runtimeconfig.json");
        var version = Environment.Version;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{version.Major}}.{{version.Minor}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{version.Major}}.{{version.Minor}}.0"
                }
              }
            }
            """;
        File.WriteAllText(configPath, json);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcessCapture(string exePath, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{exePath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000).ShouldBeTrue("Child process timed out.");
        return (proc.ExitCode, stdout, stderr);
    }

    #endregion
}
