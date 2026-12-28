using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Autofac;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Obfy.Core.Virtualization;
using Obfy.Tests.Virtualization;
using Shouldly;

namespace Obfy.Tests;

public class Wave2VmAndPackerHardeningTests
{
    private static string NewDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-wave2c-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    private static string CompileExe(
        string source,
        string dir,
        string name,
        OptimizationLevel optimization = OptimizationLevel.Release,
        IEnumerable<string>? explicitRefs = null)
    {
        var refPaths = explicitRefs ?? ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        var references = refPaths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(
            name,
            new[] { CSharpSyntaxTree.ParseText(source) },
            references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: optimization));
        var path = Path.Combine(dir, name + ".exe");
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static IObfuscationService CreateService()
    {
        var builder = new ContainerBuilder();
        builder.RegisterGeneric(typeof(NullLogger<>)).As(typeof(ILogger<>)).SingleInstance();
        builder.RegisterModule<ObfuscationModule>();
        return builder.Build().Resolve<IObfuscationService>();
    }

    private static (int ExitCode, string StdOut, string StdErr) RunDotnet(string exePath, params string[] args)
    {
        var quotedArgs = string.Join(" ", new[] { $"\"{exePath}\"" }.Concat(args.Select(a => $"\"{a}\"")));
        var start = new ProcessStartInfo("dotnet", quotedArgs)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit(30000).ShouldBeTrue("launcher timed out");
        process.WaitForExit();
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    // ---- OBF-028: VmSeed rolling keystream ----------------------------------------------------

    [Fact]
    public void VmSeed_RollingKeystream_EncryptsIdenticalBytesDifferentlyAtDifferentOffsets()
    {
        var seed = Enumerable.Range(1, 32).Select(i => (byte)(i * 7 + 3)).ToArray();
        var opMap = VmSeed.CreateOpMap(seed);
        var xorKey = VmSeed.CreateXorKey(seed);

        // Method 0: 8-byte aligned repeated LdcI4 + Pop (identical 5-byte sequence at offset 0 and 8?
        // Pad with Nop-equivalent Dup+Pop so identical LdcI4 0x11223344 sits at offset 0 and offset 8,
        // where repeating xorKey[i % 8] would have encrypted both identically).
        var method0 = new byte[]
        {
            (byte)VmOp.LdcI4, 0x44, 0x33, 0x22, 0x11, // offset 0..4
            (byte)VmOp.Pop,                            // offset 5
            (byte)VmOp.LdcI4, 0x44, 0x33, 0x22, 0x11, // offset 6..10
            (byte)VmOp.Pop,                            // offset 11
            (byte)VmOp.LdcI4, 0x44, 0x33, 0x22, 0x11, // offset 12..16
            (byte)VmOp.Pop,                            // offset 17
            (byte)VmOp.LdcI4, 0x44, 0x33, 0x22, 0x11, // offset 18..22
            (byte)VmOp.Pop,                            // offset 23
            (byte)VmOp.LdcI4, 0x44, 0x33, 0x22, 0x11, // offset 24..28 (24 % 8 == 0!)
            (byte)VmOp.Ret                             // offset 29
        };
        // Method 1 starts at offset 30 with the exact same instruction sequence at local offset 0.
        var method1 = new byte[]
        {
            (byte)VmOp.LdcI4, 0x44, 0x33, 0x22, 0x11,
            (byte)VmOp.Ret
        };
        var blob = method0.Concat(method1).ToArray();
        var starts = new[] { 0, method0.Length };

        VmSeed.Apply(blob, starts, opMap, xorKey);

        // Even at offsets 0 and 24 (multiple of 8!), rolling keystream produces distinct ciphertext.
        var sliceAt0 = blob.AsSpan(0, 5).ToArray();
        var sliceAt24 = blob.AsSpan(24, 5).ToArray();
        var sliceMethod1 = blob.AsSpan(method0.Length, 5).ToArray();
        sliceAt0.ShouldNotBe(sliceAt24);
        sliceAt0.ShouldNotBe(sliceMethod1);

        // KeyByte differs across offsets even at same mod-8 index.
        VmSeed.KeyByte(xorKey, 0, 0).ShouldNotBe(VmSeed.KeyByte(xorKey, 8, 0));
        VmSeed.KeyByte(xorKey, 0, 0).ShouldNotBe(VmSeed.KeyByte(xorKey, 0, 30));
    }

    [Fact]
    public void VmSeed_RollingKeystream_RoundTripsMultipleMethodsAccurately()
    {
        const string source = """
            public static class MathOps
            {
                public static int Double(int x) => x + x;
                public static int Compute(int a, int b) => Double(a) + Double(b) + 1;
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var dbl = VmFixHarness.Find(module, "MathOps", "Double");
        var compute = VmFixHarness.Find(module, "MathOps", "Compute");
        var selected = new[] { dbl, compute };
        var ids = new Dictionary<MethodDef, int> { [dbl] = 0, [compute] = 1 };
        var tables = new VmMemberTables();

        VmEncoder.TryEncode(dbl, ids, tables, out var c0, out var l0, out var s0, out _).ShouldBeTrue();
        VmEncoder.TryEncode(compute, ids, tables, out var c1, out var l1, out var s1, out _).ShouldBeTrue();
        var starts = new[] { 0, c0.Length };
        var blob = c0.Concat(c1).ToArray();

        var seed = SHA256.HashData("rolling-roundtrip-seed"u8);
        var opMap = VmSeed.CreateOpMap(seed);
        var xorKey = VmSeed.CreateXorKey(seed);
        var (opMapMask, xorKeyMask, idMask) = VmSeed.CreateMasks(seed);
        VmSeed.Apply(blob, starts, opMap, xorKey);

        var context = PipelineContext.ForAssembly(module, new ObfySettings());
        var vmType = VmImporter.Import(
            context,
            blob,
            starts,
            opMap,
            xorKey,
            tables.Methods,
            tables.Fields,
            tables.Types,
            selected.Select(m => VmFixHarness.Strip(m.MethodSig.RetType).ToTypeDefOrRef()).ToList(),
            selected.SelectMany(m => m.Parameters).Select(p => VmFixHarness.Strip(p.Type).ToTypeDefOrRef()).ToList(),
            selected.Select(m => m.Parameters.Count).ToArray(),
            new[] { (byte)l0, (byte)l1 },
            new[] { (byte)s0, (byte)s1 },
            opMapMask,
            xorKeyMask,
            idMask);
        var run = vmType.FindMethod("Run")!;
        VmImporter.WriteStub(dbl, run, 0, idMask);
        VmImporter.WriteStub(compute, run, 1, idMask);

        var result = VmExecuteHarness.Invoke(module, "MathOps", "Compute", 10, 11);
        result.ShouldBe(43);
    }

    // ---- OBF-028: Masked _opMap / _xorKey / method IDs + exact frames -------------------------

    [Fact]
    public async Task Virtualization_MasksOpMapXorKeyAndMethodIds_AndPacksExactFrameSizes()
    {
        const string source = """
            public static class Lib
            {
                public static int Add(int a, int b) => a + b;
                public static int WithLocals(int x)
                {
                    int a = x + 1;
                    long b = a * 2L;
                    return (int)b + 3;
                }
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Virtualization = { Enabled = true }
        });

        var result = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var vmType = module.Types.Single(t => t.Name == "Vm");
        var opMapBlob = vmType.Fields.Single(f => f.Name == "rva_opMap").InitialValue!;
        var xorKeyBlob = vmType.Fields.Single(f => f.Name == "rva_xorKey").InitialValue!;
        var localCountsBlob = vmType.Fields.Single(f => f.Name == "rva_localCounts").InitialValue!;
        var maxStacksBlob = vmType.Fields.Single(f => f.Name == "rva_maxStacks").InitialValue!;

        // Recover masks passed as the final 3 ldc.i4 arguments before Call Init in Vm..cctor.
        var cctor = vmType.FindStaticConstructor()!;
        var callInitIdx = cctor.Body.Instructions
            .Select((instr, idx) => (instr, idx))
            .Single(x => x.instr.OpCode == OpCodes.Call && x.instr.Operand is IMethod m && m.Name == "Init")
            .idx;
        var opMapMask = (byte)cctor.Body.Instructions[callInitIdx - 3].GetLdcI4Value();
        var xorKeyMask = (byte)cctor.Body.Instructions[callInitIdx - 2].GetLdcI4Value();
        var idMask = cctor.Body.Instructions[callInitIdx - 1].GetLdcI4Value();

        opMapMask.ShouldNotBe((byte)0);
        xorKeyMask.ShouldNotBe((byte)0);
        idMask.ShouldNotBe(0);

        // Raw RVA opMap blob is masked (does NOT contain the plaintext 1..OpCount permutation).
        var rawUsed = opMapBlob.Where(b => b != 0xFF).OrderBy(b => b).ToArray();
        rawUsed.ShouldNotBe(Enumerable.Range(1, VmSeed.OpCount).Select(i => (byte)i).ToArray());

        // Unmasking opMap recovers OpCount + CloneSlotCount distinct permuted switch indices in 1..TotalSwitchSlotCount.
        var unmaskedOpMap = new byte[256];
        for (var i = 0; i < 256; i++)
            unmaskedOpMap[i] = (byte)(opMapBlob[i] ^ (byte)(opMapMask ^ (i * 31)));
        var mappedSlots = unmaskedOpMap.Where(b => b != 0xFF).OrderBy(b => b).ToArray();
        mappedSlots.Length.ShouldBe(VmSeed.OpCount + VmSeed.CloneSlotCount);
        mappedSlots.Distinct().Count().ShouldBe(VmSeed.OpCount + VmSeed.CloneSlotCount);
        mappedSlots.ShouldAllBe(b => b >= 1 && b <= VmSeed.TotalSwitchSlotCount);

        // Raw xorKey differs from the unmasked key.
        var unmaskedXorKey = new byte[8];
        for (var i = 0; i < 8; i++)
            unmaskedXorKey[i] = (byte)(xorKeyBlob[i] ^ (byte)(xorKeyMask ^ (i * 17)));
        xorKeyBlob.ShouldNotBe(unmaskedXorKey);

        // Every stub passes masked id != 0 (and outside 0..255).
        var lib = module.Types.Single(t => t.Name == "Lib");
        var addStubId = lib.FindMethod("Add")!.Body.Instructions[0].GetLdcI4Value();
        var localsStubId = lib.FindMethod("WithLocals")!.Body.Instructions[0].GetLdcI4Value();
        addStubId.ShouldNotBe(0);
        localsStubId.ShouldNotBe(0);
        new[] { addStubId ^ idMask, localsStubId ^ idMask }.OrderBy(x => x).ShouldBe(new[] { 0, 1 });

        // Exact frame sizing: Add has 0 locals and small stack; neither uses 256/64.
        localCountsBlob.ShouldContain((byte)0);
        localCountsBlob.ShouldAllBe(lc => lc < 10);
        maxStacksBlob.ShouldAllBe(ms => ms > 0 && ms <= 8);

        VmExecuteHarness.Invoke(module, "Lib", "Add", 17, 25).ShouldBe(42);
        VmExecuteHarness.Invoke(module, "Lib", "WithLocals", 10).ShouldBe(25);
    }

    // ---- OBF-028: Complexity-prioritized selection --------------------------------------------

    [Fact]
    public async Task Virtualization_ComplexitySelection_PrioritizesComplexMethodOverTrivialGetter()
    {
        // Alphabetically "AaaGetter" sorts before "ZzzBranchy", so alphabetical selection with
        // MaxMethods = 1 would protect AaaGetter and leave ZzzBranchy unprotected.
        const string source = """
            public static class Lib
            {
                public static int AaaGetter() => 7;

                public static int ZzzBranchy(int a, int b)
                {
                    int acc = 0;
                    for (int i = 0; i < a; i++)
                    {
                        if ((i & 1) == 0)
                            acc += b;
                        else
                            acc += b * 2 + 1;
                    }
                    return acc;
                }
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Virtualization = { Enabled = true, MaxMethods = 1 }
        });

        var result = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.ProtectionsApplied.ShouldBe(1);

        var lib = module.Types.Single(t => t.Name == "Lib");
        CallsRun(lib.FindMethod("ZzzBranchy")!).ShouldBeTrue("complex method must be prioritized");
        CallsRun(lib.FindMethod("AaaGetter")!).ShouldBeFalse("trivial getter should be left behind");

        VmExecuteHarness.Invoke(module, "Lib", "AaaGetter").ShouldBe(7);
        VmExecuteHarness.Invoke(module, "Lib", "ZzzBranchy", 4, 3).ShouldBe(20);
    }

    // ---- OBF-028: OpCodes.Switch virtualization & execution -----------------------------------

    [Fact]
    public async Task Virtualization_SwitchMethod_ExecutesAllCasesAndDefaultAccurately()
    {
        const string source = """
            public static class Switcher
            {
                public static int Dispatch(int x)
                {
                    switch (x)
                    {
                        case 0: return 100;
                        case 1: return 201;
                        case 2: return 302;
                        case 3: return 403;
                        case 4: return 504;
                        default: return x * 10 - 1;
                    }
                }
            }
            """;
        using var oracle = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var oracleMethod = VmFixHarness.Find(oracle, "Switcher", "Dispatch");
        oracleMethod.Body.Instructions.ShouldContain(i => i.OpCode.Code == Code.Switch,
            "Release C# switch over 0..4 must emit CIL OpCodes.Switch");

        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Virtualization = { Enabled = true }
        });

        var result = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var dispatch = VmFixHarness.Find(module, "Switcher", "Dispatch");
        CallsRun(dispatch).ShouldBeTrue();
        context.SkippedItems.ShouldBeEmpty();

        var inputs = new[] { -5, -1, 0, 1, 2, 3, 4, 5, 42, int.MinValue + 1000 };
        var expected = (object?[])VmExecuteHarness.Invoke(oracle, assembly =>
        {
            var m = VmExecuteHarness.GetType(assembly, "Switcher").GetMethod("Dispatch")!;
            return inputs.Select(x => m.Invoke(null, new object[] { x })).ToArray();
        });
        var actual = (object?[])VmExecuteHarness.Invoke(module, assembly =>
        {
            var m = VmExecuteHarness.GetType(assembly, "Switcher").GetMethod("Dispatch")!;
            return inputs.Select(x => m.Invoke(null, new object[] { x })).ToArray();
        });
        actual.ShouldBe(expected);
    }

    // ---- OBF-028: Cached Ldstr inside a loop --------------------------------------------------

    [Fact]
    public async Task Virtualization_LdstrInLoop_ExecutesAccuratelyWithCaching()
    {
        const string source = """
            public static class LoopStrings
            {
                public static int RepeatCheck(int count)
                {
                    string? first = null;
                    string? last = null;
                    int totalLen = 0;
                    for (int i = 0; i < count; i++)
                    {
                        string s = "vm-cached-literal";
                        if (first is null)
                            first = s;
                        last = s;
                        totalLen += s.Length;
                    }
                    bool sameRef = object.ReferenceEquals(first, last)
                        && object.ReferenceEquals(first, "vm-cached-literal");
                    return sameRef ? totalLen : -1;
                }
            }
            """;
        using var module = VmFixHarness.Compile(source, OptimizationLevel.Release);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            Virtualization = { Enabled = true }
        });

        var result = await new VirtualizationObfuscator(NullLogger<VirtualizationObfuscator>.Instance)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var method = VmFixHarness.Find(module, "LoopStrings", "RepeatCheck");
        CallsRun(method).ShouldBeTrue();

        VmExecuteHarness.Invoke(module, "LoopStrings", "RepeatCheck", 250).ShouldBe(250 * "vm-cached-literal".Length);
    }

    // ---- OBF-030: ManagedLauncherPacker hardening ---------------------------------------------

    [Fact]
    public async Task ManagedLauncherPacker_EncryptsPackedResource_ObfuscatesLauncher_AndRunsEndToEnd()
    {
        var dir = NewDir("launcher-hardened");
        try
        {
            const string source = """
                using System;
                public static class Program
                {
                    public static int Main(string[] args)
                    {
                        Console.WriteLine("PAYLOAD_OK:" + (args.Length > 0 ? args[0] : "none"));
                        return 37;
                    }
                }
                """;
            var input = CompileExe(source, dir, "SecretApp");
            var output = Path.Combine(dir, "SecretApp.obf.exe");
            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = true, MinStringLength = 3 },
                Protection = { MethodEncryption = true },
                Packing = { Enabled = true, Rid = "portable" }
            };

            var result = await CreateService().ObfuscateAsync(input, output, settings);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var launcher = ManagedLauncherPacker.LauncherPathFor(output);
            File.Exists(launcher).ShouldBeTrue();

            using (var launcherModule = ModuleDefMD.Load(File.ReadAllBytes(launcher)))
            {
                launcherModule.EntryPoint.ShouldNotBeNull();

                // 1. Embedded payload resource uses a randomized name (never "packed.dll") and is Deflate-compressed + AES-256-GCM encrypted (not plaintext PE "MZ").
                var embeddedResources = launcherModule.Resources.OfType<EmbeddedResource>().ToList();
                embeddedResources.Count.ShouldBe(1);
                var resource = embeddedResources[0];
                resource.Name.String.ShouldNotBe("packed.dll");
                resource.Name.String.Length.ShouldBeGreaterThanOrEqualTo(8);
                var resBytes = resource.CreateReader().ToArray();
                var payloadDiskBytes = File.ReadAllBytes(output);
                resBytes.Length.ShouldBeGreaterThan(12 + 16 + 4);
                resBytes.Length.ShouldBeLessThan(12 + 16 + payloadDiskBytes.Length);
                (resBytes[0] == (byte)'M' && resBytes[1] == (byte)'Z').ShouldBeFalse(
                    "encrypted resource must not start with MZ PE header");
                resBytes.AsSpan(28).ToArray().ShouldNotBe(payloadDiskBytes);

                // 2. Launcher assembly itself is obfuscated (StringEncryption Xor + SymbolRenaming Hash + ControlFlow OpaquePredicate).
                launcherModule.Types.ShouldNotContain(t => t.Name == "MethodImageDecryptor");
                var entryType = launcherModule.EntryPoint!.DeclaringType;
                entryType.Methods.ShouldNotContain(m => m.Name == "InvokeEntryPoint");
                entryType.Methods.ShouldNotContain(m => m.Name == "ResolveUnmanagedSibling");
                entryType.Methods.ShouldNotContain(m => m.Name == "GetPortableRid");
                entryType.Methods.ShouldNotContain(m => m.Name == "TryLoadUnmanagedFromDirectory");

                // Launcher strings (including the randomized resource name and "obfy-packed") are encrypted.
                var launcherStrings = launcherModule.Types
                    .SelectMany(t => t.Methods)
                    .Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions)
                    .Where(i => i.OpCode == OpCodes.Ldstr && i.Operand is string)
                    .Select(i => (string)i.Operand)
                    .ToList();
                launcherStrings.ShouldNotContain(resource.Name.String);
                launcherStrings.ShouldNotContain("obfy-packed");

                // Second pack produces a distinct randomized resource name.
                var output2 = Path.Combine(dir, "SecretApp2.obf.exe");
                File.Copy(output, output2);
                var launcher2 = ManagedLauncherPacker.Pack(output2, input);
                using (var launcherModule2 = ModuleDefMD.Load(File.ReadAllBytes(launcher2)))
                {
                    var res2 = launcherModule2.Resources.OfType<EmbeddedResource>().Single();
                    res2.Name.String.ShouldNotBe(resource.Name.String);
                }

                // Opaque predicates inject Environment.get_TickCount / ProcessorCount / etc.
                var allCalledMembers = launcherModule.Types
                    .SelectMany(t => t.Methods)
                    .Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions)
                    .Select(i => i.Operand)
                    .OfType<IMemberRef>()
                    .Select(m => m.Name.String)
                    .ToHashSet(StringComparer.Ordinal);
                allCalledMembers.Any(name =>
                    name is "get_TickCount" or "get_TickCount64" or "get_ProcessorCount" or "get_CurrentManagedThreadId" or "get_MaxGeneration").ShouldBeTrue();
            }

            // 3. Encrypted launcher runs end-to-end (including MethodImageDecryptor + AES-GCM decrypt).
            var (exit, stdout, stderr) = RunDotnet(launcher, "token42");
            exit.ShouldBe(37, stderr);
            stdout.ShouldContain("PAYLOAD_OK:token42");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void ManagedLauncherPacker_HonorsNet8TargetFramework_AndRunsOnNet8WhenInstalled()
    {
        var dir = NewDir("launcher-net8");
        try
        {
            const string source = """
                [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
                public static class Program
                {
                    public static int Main()
                    {
                        System.Console.WriteLine("RUNTIME_MAJOR=" + System.Environment.Version.Major);
                        return 29;
                    }
                }
                """;
            var net8Target = TargetFramework.Find("net8.0");
            var input = CompileExe(
                source,
                dir,
                "Net8PortableApp",
                OptimizationLevel.Release,
                net8Target?.ReferenceFiles);
            var output = Path.Combine(dir, "Net8PortableApp.obf.exe");
            File.Copy(input, output);

            var launcher = ManagedLauncherPacker.Pack(output, input);
            var runtimeConfig = File.ReadAllText(ManagedLauncherPacker.RuntimeConfigPathFor(output));

            using var doc = JsonDocument.Parse(runtimeConfig);
            var opts = doc.RootElement.GetProperty("runtimeOptions");
            opts.GetProperty("tfm").GetString().ShouldBe("net8.0");
            opts.GetProperty("framework").GetProperty("version").GetString().ShouldBe("8.0.0");

            // Framework references on the launcher must be retargeted to 8.0.0.0 so .NET 8 can load it.
            using (var launcherMod = ModuleDefMD.Load(File.ReadAllBytes(launcher)))
            {
                launcherMod.GetAssemblyRefs()
                    .ShouldAllBe(ar => ar.Version.Major <= 8);
            }

            if (net8Target is not null)
            {
                var (exit, stdout, stderr) = RunDotnet(launcher);
                exit.ShouldBe(29, stderr);
                stdout.ShouldContain("RUNTIME_MAJOR=8");
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void VmEncoder_StackUnderflow_SkipsCleanlyAndRollsBackTables()
    {
        var module = new ModuleDefUser("VmUnderflow", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        new AssemblyDefUser("VmUnderflow", new Version(1, 0, 0, 0)).Modules.Add(module);
        var type = new TypeDefUser("Test", "Host", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(type);

        var helper = new MethodDefUser(
            "Ping",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions = { Instruction.Create(OpCodes.Ldc_I4_1), Instruction.Create(OpCodes.Ret) }
            }
        };
        type.Methods.Add(helper);

        // Underflow on Pop with empty stack before calling helper.
        var bad = new MethodDefUser(
            "Bad",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static)
        {
            Body = new CilBody
            {
                Instructions =
                {
                    Instruction.Create(OpCodes.Call, helper),
                    Instruction.Create(OpCodes.Pop),
                    Instruction.Create(OpCodes.Pop),
                    Instruction.Create(OpCodes.Ldc_I4_0),
                    Instruction.Create(OpCodes.Ret)
                }
            }
        };
        type.Methods.Add(bad);

        var tables = new VmMemberTables();
        var ok = VmEncoder.TryEncode(
            bad,
            new Dictionary<MethodDef, int>(),
            tables,
            out _,
            out _,
            out _,
            out var skipReason);
        ok.ShouldBeFalse();
        skipReason.ShouldBe(VmSkipReasons.StackHeightMismatch);
        tables.Methods.ShouldBeEmpty();
    }

    private static bool CallsRun(MethodDef method) =>
        method.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "Run");
}
