using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Loader;
using System.Text;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Tests.CoreServices;
using Shouldly;

namespace Obfy.Tests;

public class Wave4AntiReSelfProtectionTests : IDisposable
{
    private readonly string _dir = CoreServicesTestSupport.NewTempDirectory("obfy-wave4b");

    public void Dispose()
    {
        CoreServicesTestSupport.DeleteQuietly(_dir);
        GC.SuppressFinalize(this);
    }

    #region OBF-017: Anti-RE Helper String & Constant Self-Protection

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    public async Task AntiReHelpers_HaveZeroPlaintextLdstr_AndObfuscatedMagicConstants_AndExecuteCleanly(RuntimeProfile profile)
    {
        const string source = """
            public static class SelfProtectedSamples
            {
                public static int Compute(int x) => x * 2 + 12;
            }
            """;

        const string runnerSource = """
            using System;
            using System.IO;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var mode = args[0];
                    var path = args[1];
                    var alc = new AssemblyLoadContext("w4-obf017", isCollectible: true);
                    var asm = mode == "stream"
                        ? alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)))
                        : alc.LoadFromAssemblyPath(path);
                    return (int)asm.GetType("SelfProtectedSamples")!.GetMethod("Compute")!.Invoke(null, [15])!;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"SelfProt_{profile}", source);
        var outputPath = Path.Combine(_dir, $"SelfProt_{profile}.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, $"SelfProtRunner_{profile}", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.RuntimeProfile = profile;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDump = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var outputBytes = await File.ReadAllBytesAsync(outputPath);
        using (var module = ModuleDefMD.Load(outputBytes))
        {
            var antiDebug = module.Types.Single(t => t.Name == "<AntiDebug>");
            AssertZeroLdstrInType(antiDebug);

            var check = antiDebug.FindMethod("Check")!;
            check.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x5A5A).ShouldBeFalse();
            check.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Xor);

            if (profile == RuntimeProfile.Default)
            {
                var antiDump = module.Types.Single(t => t.Name == "<AntiDump>");
                AssertZeroLdstrInType(antiDump);

                var neutralize = antiDump.FindMethod("NeutralizeDumpers")!;
                neutralize.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x40).ShouldBeFalse();

                var wipe = antiDump.FindMethod("Wipe")!;
                wipe.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x1000).ShouldBeFalse();
                wipe.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x20B).ShouldBeFalse();
                // VirtualProtect flag 0x40 in Wipe is XOR-split; only the min e_lfanew bound (64) may remain as raw ldc.i4.
                wipe.Body.Instructions.Count(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x40).ShouldBe(1);

                var antiTamper = module.Types.Single(t => t.Name == "<AntiTamper>");
                AssertZeroLdstrInType(antiTamper);

                var resolveSn = antiTamper.FindMethod("ResolveStrongNameRange")!;
                // Only the PE OptionalHeader CheckSum offset (+64 == 0x40) remains; signature-scanning constants are XOR-split.
                resolveSn.Body.Instructions.Count(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x40).ShouldBe(1);
                resolveSn.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x20B).ShouldBeFalse();
                resolveSn.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x10B).ShouldBeFalse();
                resolveSn.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x4D).ShouldBeFalse();
                resolveSn.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x5A).ShouldBeFalse();
                resolveSn.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x50).ShouldBeFalse();
                resolveSn.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x45).ShouldBeFalse();
            }
            else
            {
                module.Types.Any(t => t.Name == "<AntiDump>").ShouldBeFalse();
                module.Types.Any(t => t.Name == "<AntiTamper>").ShouldBeFalse();
            }
        }

        // Verify no plaintext Anti-RE strings remain anywhere in the PE image (ASCII or UTF-16LE).
        string[] forbiddenLiterals =
        [
            "dbghelp.dll",
            "dbgcore.dll",
            "MiniDumpWriteDump",
            "/proc/self/status",
            "TracerPid:",
            "CORECLR_ENABLE_PROFILING",
            "COR_ENABLE_PROFILING",
            "Obfy anti-tamper: assembly integrity check failed",
            "Obfy anti-tamper",
            "PROCESSOR_ARCHITECTURE"
        ];
        foreach (var literal in forbiddenLiterals)
        {
            outputBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(literal)).ShouldBe(-1, $"ASCII '{literal}' leaked in PE");
            outputBytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(literal)).ShouldBe(-1, $"UTF-16LE '{literal}' leaked in PE");
        }

        var (diskExit, _, diskErr) = RunProcessCleanEnv(runnerPath, $"disk \"{outputPath}\"");
        diskExit.ShouldBe(42, diskErr);

        var (streamExit, _, streamErr) = RunProcessCleanEnv(runnerPath, $"stream \"{outputPath}\"");
        streamExit.ShouldBe(42, streamErr);
    }

    [Fact]
    public async Task AntiDump_Net461_ObfuscatesProcessorArchitectureAndArmWithoutLdstr()
    {
        var module = new ModuleDefUser("LegacyApp461", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var asm = new AssemblyDefUser("LegacyApp461", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);
        var tfAttr = FrameworkReferences.Type(module, "System.Runtime.Versioning", "TargetFrameworkAttribute");
        var tfCtor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String),
            tfAttr);
        asm.CustomAttributes.Add(new CustomAttribute(tfCtor, [new CAArgument(module.CorLibTypes.String, ".NETFramework,Version=v4.6.1")]));
        module.Types.Add(new TypeDefUser("Ns", "Program", module.CorLibTypes.Object.TypeDefOrRef));

        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDump = true } });
        var result = await new AntiDumpObfuscator(NullLogger<AntiDumpObfuscator>.Instance).ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var antiDump = module.Types.Single(t => t.Name == "<AntiDump>");
        AssertZeroLdstrInType(antiDump);

        var neutralize = antiDump.FindMethod("NeutralizeDumpers")!;
        var dsCalls = neutralize.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name.String.StartsWith("<ds", StringComparison.Ordinal))
            .ToList();
        dsCalls.Count.ShouldBe(5); // PROCESSOR_ARCHITECTURE, ARM, dbghelp.dll, dbgcore.dll, MiniDumpWriteDump
    }

    #endregion

    #region OBF-025: In-Memory IL Integrity Hashing (VerifyInMemoryIl)

    [Fact]
    public async Task AntiTamper_VerifyInMemoryIl_RunsOnDiskAndLoadFromStream_WithControlFlowReferenceProxyAndRenaming()
    {
        const string source = """
            public static class InMemoryTarget
            {
                public static int Step(int x) => (x & 1) == 0 ? x * 3 : x + 5;
                public static int Compute(int x) => Step(x) + Step(x + 1);
            }
            """;

        const string runnerSource = """
            using System;
            using System.IO;
            using System.Reflection;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var mode = args[0];
                    var path = args[1];
                    var alc = new AssemblyLoadContext("w4-il-full", isCollectible: true);
                    var asm = mode == "stream"
                        ? alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)))
                        : alc.LoadFromAssemblyPath(path);
                    var t = asm.GetType("InMemoryTarget")!;
                    return (int)t.GetMethod("Compute")!.Invoke(null, [6])!;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "InMemFull", source);
        var outputPath = Path.Combine(_dir, "InMemFull.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "InMemFullRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDump = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = true;
        settings.ControlFlow.Enabled = true;
        settings.ControlFlow.Mode = ControlFlowMode.Combined;
        settings.ControlFlow.Intensity = 100;
        settings.Protection.ReferenceProxy = true;
        settings.Protection.ProxyExternalCalls = true;
        settings.SymbolRenaming.Enabled = true;
        settings.SymbolRenaming.RenameTypes = true;
        settings.SymbolRenaming.RenameMethods = true;
        settings.SymbolRenaming.RenameFields = true;
        settings.SymbolRenaming.RenameNamespaces = true;
        settings.SymbolRenaming.PreservePublicApi = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        using (var module = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            module.Types.Any(t => t.Namespace.String == "Obfy.Runtime").ShouldBeFalse(
                "SymbolRenaming should rename all Obfy.Runtime helper types.");

            // Anti-tamper helper type holds two 48-byte HasFieldRVA blobs (_blob and _ilBlob),
            // and the 32-byte IL hash slot in _ilBlob must be patched (non-zero).
            var rvaBlobs = module.GetTypes()
                .SelectMany(t => t.Fields)
                .Where(f => f.HasFieldRVA && f.InitialValue is { Length: 48 })
                .ToList();
            rvaBlobs.Count.ShouldBeGreaterThanOrEqualTo(2);
            rvaBlobs.ShouldAllBe(f => f.InitialValue!.Skip(16).Any(b => b != 0));
        }

        // Step(6) = 18, Step(7) = 12 => 30
        var (diskExit, _, diskErr) = RunProcessCleanEnv(runnerPath, $"disk \"{outputPath}\"");
        diskExit.ShouldBe(30, diskErr);

        var (streamExit, _, streamErr) = RunProcessCleanEnv(runnerPath, $"stream \"{outputPath}\"");
        streamExit.ShouldBe(30, streamErr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AntiTamper_VerifyInMemoryIl_DetectsSingleByteIlPatch_OnLoadFromStreamAssembly(
        bool verifyInMemoryIl)
    {
        const string source = """
            public static class IlTamperSubject
            {
                public static int Compute() => 1042;
            }
            """;

        const string runnerSource = """
            using System;
            using System.IO;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var bytes = File.ReadAllBytes(args[0]);
                    var alc = new AssemblyLoadContext("w4-stream-tamper", isCollectible: true);
                    var asm = alc.LoadFromStream(new MemoryStream(bytes));
                    var val = (int)asm.GetType("IlTamperSubject")!.GetMethod("Compute")!.Invoke(null, null)!;
                    Console.WriteLine("RESULT=" + val);
                    return 0;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, $"StreamTamper_{verifyInMemoryIl}", source);
        var outputPath = Path.Combine(_dir, $"StreamTamper_{verifyInMemoryIl}.obf.dll");
        var tamperedPath = Path.Combine(_dir, $"StreamTamper_{verifyInMemoryIl}.tampered.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, $"StreamTamperRunner_{verifyInMemoryIl}", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = verifyInMemoryIl;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;

        using var container = CoreServicesTestSupport.BuildContainer();
        var result = await container.Resolve<IObfuscationService>().ObfuscateAsync(inputPath, outputPath, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Baseline LoadFromStream succeeds and prints RESULT=1042 (exit 0 to avoid POSIX 8-bit exit truncation).
        var (okExit, okOut, okErr) = RunProcessCleanEnv(runnerPath, $"\"{outputPath}\"");
        okExit.ShouldBe(0, okErr);
        okOut.ShouldContain("RESULT=1042");

        // Patch a single byte of the monitored method's IL (`ldc.i4 1042` -> `ldc.i4 1043`)
        // without corrupting metadata headers. On LoadFromStream (Assembly.Location == ""),
        // disk-only AntiTamper skips verification and prints RESULT=1043, whereas VerifyInMemoryIl FailFasts.
        var bytes = await File.ReadAllBytesAsync(outputPath);
        using (var module = ModuleDefMD.Load(bytes))
        {
            var compute = module.Types.Single(t => t.Name == "IlTamperSubject").FindMethod("Compute")!;
            var ilStart = GetMethodIlStartFileOffset(module, bytes, compute);
            var ldcInstr = compute.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldc_I4 && i.GetLdcI4Value() == 1042);
            var operandOffset = ilStart + (int)ldcInstr.Offset + 1;
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(operandOffset)).ShouldBe(1042);
            bytes[operandOffset] ^= 0x01; // 1042 -> 1043
        }

        await File.WriteAllBytesAsync(tamperedPath, bytes);
        var (tamperExit, tamperOut, tamperErr) = RunProcessCleanEnv(runnerPath, $"\"{tamperedPath}\"");

        if (verifyInMemoryIl)
        {
            tamperExit.ShouldNotBe(0);
            tamperOut.ShouldNotContain("RESULT=1042");
            tamperOut.ShouldNotContain("RESULT=1043");
            tamperErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
        }
        else
        {
            tamperExit.ShouldBe(0, tamperErr);
            tamperOut.ShouldContain("RESULT=1043");
        }
    }

    [Fact]
    public async Task AntiTamper_VerifyInMemoryIl_WithMethodEncryption_MonitorsUnencryptedHelpers_AndDetectsHelperTamper()
    {
        const string source = """
            public static class EncryptedTarget
            {
                public static int Secret(int a, int b) => a * 10 + b + 2;
            }
            """;

        const string runnerSource = """
            using System;
            using System.IO;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var mode = args[0];
                    var path = args[1];
                    var alc = new AssemblyLoadContext("w4-me-il", isCollectible: true);
                    var asm = mode == "stream"
                        ? alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)))
                        : alc.LoadFromAssemblyPath(path);
                    return (int)asm.GetType("EncryptedTarget")!.GetMethod("Secret")!.Invoke(null, [3, 10])!;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "MeIlTarget", source);
        var outputPath = Path.Combine(_dir, "MeIlTarget.obf.dll");
        var tamperedPath = Path.Combine(_dir, "MeIlTarget.tampered-helper.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "MeIlRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;
        settings.Protection.AntiTamper.CheckEntryPoint = false;
        settings.Protection.MethodEncryption = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var pipeResult = await pipeline.ExecuteAsync(context);
        pipeResult.Success.ShouldBeTrue(pipeResult.ErrorMessage);

        context.AntiTamperMetadata.ShouldNotBeNull();
        context.MethodEncryptionMetadata.ShouldNotBeNull();
        var monitored = context.AntiTamperMetadata!.InMemoryIlMethods;
        monitored.ShouldNotBeEmpty();

        var encryptedMethods = context.MethodEncryptionMetadata!.Entries.Select(e => e.Method).ToHashSet();
        monitored.ShouldAllBe(m => !encryptedMethods.Contains(m));
        monitored.ShouldContain(m => m.DeclaringType.Name == "<AntiTamper>" && m.Name == "Verify");
        monitored.ShouldContain(m => m.DeclaringType.Name == "<AntiDebug>" && m.Name == "Check");

        await processor.SaveAsync(context, outputPath);

        if (OperatingSystem.IsWindows())
        {
            // Disk execution works cleanly (3 * 10 + 10 + 2 = 42).
            // MethodEncryption relies on kernel32!VirtualProtect and is Windows-only.
            var (diskExit, _, diskErr) = RunProcessCleanEnv(runnerPath, $"disk \"{outputPath}\"");
            diskExit.ShouldBe(42, diskErr);
        }

        // Patch 1 byte in <AntiDebug>.Check (500 -> 501 throttle constant) and load via LoadFromStream
        // (where disk AntiTamper is skipped, but VerifyInMemoryIl catches the helper IL mutation).
        var bytes = await File.ReadAllBytesAsync(outputPath);
        using (var module = ModuleDefMD.Load(bytes))
        {
            var check = module.Types.Single(t => t.Name == "<AntiDebug>").FindMethod("Check")!;
            var ilStart = GetMethodIlStartFileOffset(module, bytes, check);
            var throttleInstr = check.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldc_I4 && i.GetLdcI4Value() == 500);
            var operandOffset = ilStart + (int)throttleInstr.Offset + 1;
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(operandOffset)).ShouldBe(500);
            bytes[operandOffset] ^= 0x01; // 500 -> 501
        }

        await File.WriteAllBytesAsync(tamperedPath, bytes);
        var (tamperExit, _, tamperErr) = RunProcessCleanEnv(runnerPath, $"stream \"{tamperedPath}\"");
        tamperExit.ShouldNotBe(0);
        tamperExit.ShouldNotBe(42);
        tamperErr.ShouldContain("Obfy anti-tamper: assembly integrity check failed");
    }

    [Fact]
    public async Task AntiTamper_VerifyInMemoryIlFalse_PreservesInjectedSingletonAndOmitsIlBlob()
    {
        const string source = """
            public static class DefaultTamperTarget
            {
                public static int Value() => 7;
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "DefaultAtTarget", source);
        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = false;

        var context = await processor.LoadAsync(inputPath, settings);
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        context.AntiTamperMetadata.ShouldNotBeNull();
        context.AntiTamperMetadata!.BlobField.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker!.Length.ShouldBe(AntiTamperMetadata.MagicSize);
        context.AntiTamperMetadata.IlBlobField.ShouldBeNull();
        context.AntiTamperMetadata.InMemoryIlMethods.ShouldBeEmpty();

        var antiTamper = context.Module!.Types.Single(t => t.Name == "<AntiTamper>");
        antiTamper.FindField("_ilBlob").ShouldBeNull();
        antiTamper.FindMethod("VerifyInMemoryIl").ShouldBeNull();
    }

    [Fact]
    public async Task AntiTamper_VerifyInMemoryIl_CapsSelectionAtSixteenMethods_AndExecutesCleanly()
    {
        var methodDefs = string.Join(Environment.NewLine, Enumerable.Range(0, 24)
            .Select(i => $"    public static int M{i}(int x) => x + {i + 1};"));
        var source = $$"""
            public static class ManyMethods
            {
                static ManyMethods() { }
                public static T GenericEcho<T>(T v) => v;
            {{methodDefs}}
                public static int RunAll() => M0(1) + M23(1);
            }
            """;

        const string runnerSource = """
            using System;
            using System.IO;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var alc = new AssemblyLoadContext("w4-cap", isCollectible: true);
                    var asm = alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(args[0])));
                    return (int)asm.GetType("ManyMethods")!.GetMethod("RunAll")!.Invoke(null, null)!;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "ManyMethodsLib", source);
        var outputPath = Path.Combine(_dir, "ManyMethodsLib.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "ManyMethodsRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var selected = context.AntiTamperMetadata!.InMemoryIlMethods;
        selected.Count.ShouldBe(16);
        selected.ShouldAllBe(m =>
            !m.HasGenericParameters &&
            !m.DeclaringType.HasGenericParameters &&
            !m.IsAbstract &&
            !m.IsPinvokeImpl &&
            !m.IsStaticConstructor);

        await processor.SaveAsync(context, outputPath);

        // M0(1) = 2, M23(1) = 25 => 27
        var (exit, _, err) = RunProcessCleanEnv(runnerPath, $"\"{outputPath}\"");
        exit.ShouldBe(27, err);
    }

    [Fact]
    public async Task AntiTamper_VerifyInMemoryIl_ReservesCriticalHelpers_AndFoldsBridgeSecret()
    {
        var methodDefs = string.Join(Environment.NewLine, Enumerable.Range(0, 24)
            .Select(i => $"    public static int M{i}(int x) => x + {i + 1};"));
        var source = $$"""
            public static class ManyBridgeMethods
            {
            {{methodDefs}}
                public static string Label() => "OBFY-BRIDGE-IL-FOLD-9142";
                public static int RunAll() => M0(1) + M23(1) + Label().Length;
            }
            """;

        const string runnerSource = """
            using System;
            using System.IO;
            using System.Runtime.Loader;

            public static class Runner
            {
                public static int Main(string[] args)
                {
                    var mode = args[0];
                    var path = args[1];
                    var alc = new AssemblyLoadContext("w4-reserve", isCollectible: true);
                    var asm = mode == "stream"
                        ? alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)))
                        : alc.LoadFromAssemblyPath(path);
                    return (int)asm.GetType("ManyBridgeMethods")!.GetMethod("RunAll")!.Invoke(null, null)!;
                }
            }
            """;

        var inputPath = CoreServicesTestSupport.CompileLibrary(_dir, "ReserveBridgeLib", source);
        var outputPath = Path.Combine(_dir, "ReserveBridgeLib.obf.dll");
        var runnerPath = CoreServicesTestSupport.CompileExe(_dir, "ReserveBridgeRunner", runnerSource);
        WriteRuntimeConfig(runnerPath);

        var settings = CoreServicesTestSupport.AllOff();
        settings.StringEncryption.Enabled = true;
        settings.Protection.AntiDebug = true;
        settings.Protection.AntiDump = true;
        settings.Protection.AntiTamper.Enabled = true;
        settings.Protection.AntiTamper.VerifyInMemoryIl = true;
        settings.Protection.AntiTamper.CheckModuleInitializer = true;

        using var container = CoreServicesTestSupport.BuildContainer();
        var processor = container.Resolve<IAssemblyProcessor>();
        var pipeline = container.Resolve<IObfuscationPipeline>();
        var context = await processor.LoadAsync(inputPath, settings);
        var result = await pipeline.ExecuteAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var selected = context.AntiTamperMetadata!.InMemoryIlMethods;
        selected.Count.ShouldBe(16);
        selected.ShouldContain(m => m.DeclaringType.Name == "<AntiTamper>" && m.Name == "Verify");
        selected.ShouldContain(m => m.DeclaringType.Name == "<AntiDebug>" && m.Name == "Check");
        selected.ShouldContain(m => m.DeclaringType.Name == "<AntiDump>" && m.Name == "Wipe");

        await processor.SaveAsync(context, outputPath);

        using (var saved = ModuleDefMD.Load(await File.ReadAllBytesAsync(outputPath)))
        {
            var at = saved.Types.Single(t => t.FullName == "Obfy.Runtime.<AntiTamper>");
            var ilMethod = at.FindMethod("VerifyInMemoryIl").ShouldNotBeNull();
            ilMethod.MethodSig.RetType.ShouldBeOfType<SZArraySig>()
                .Next.ElementType.ShouldBe(ElementType.U1);
            var ilBlob = at.FindField("_ilBlob").ShouldNotBeNull();
            ilBlob.InitialValue.Length.ShouldBe(AntiTamperMetadata.IlBridgeBlobSize);
        }

        // M0(1)=2, M23(1)=25, Label().Length=24 => 51
        var (diskExit, _, diskErr) = RunProcessCleanEnv(runnerPath, $"disk \"{outputPath}\"");
        diskExit.ShouldBe(51, diskErr);
        var (streamExit, _, streamErr) = RunProcessCleanEnv(runnerPath, $"stream \"{outputPath}\"");
        streamExit.ShouldBe(51, streamErr);
    }

    #endregion

    #region Helpers

    private static void AssertZeroLdstrInType(TypeDef type)
    {
        foreach (var method in type.Methods.Where(m => m.HasBody))
        {
            method.Body.Instructions.ShouldNotContain(
                i => i.OpCode == OpCodes.Ldstr,
                $"{type.FullName}.{method.Name} leaked a plaintext OpCodes.Ldstr.");
        }
    }

    private static int GetMethodIlStartFileOffset(ModuleDefMD module, byte[] peBytes, MethodDef method)
    {
        var rvaOffset = (int)module.Metadata.PEImage.ToFileOffset(method.RVA);
        var flags = peBytes[rvaOffset];
        var headerBytes = (flags & 0x03) == 0x03 ? ((peBytes[rvaOffset + 1] >> 4) * 4) : 1;
        return rvaOffset + headerBytes;
    }

    private static void WriteRuntimeConfig(string exePath)
    {
        var major = Environment.Version.Major;
        var minor = Environment.Version.Minor;
        var json = $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{major}}.{{minor}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{major}}.{{minor}}.0"
                }
              }
            }
            """;
        File.WriteAllText(Path.ChangeExtension(exePath, ".runtimeconfig.json"), json);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcessCleanEnv(string exePath, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{exePath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment.Remove("CORECLR_ENABLE_PROFILING");
        psi.Environment.Remove("COR_ENABLE_PROFILING");
        psi.Environment.Remove("CORECLR_PROFILER");
        psi.Environment.Remove("COR_PROFILER");

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue("Child process timed out.");
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    #endregion
}
