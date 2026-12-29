using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Attributes;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Services;
using Obfy.Core.Services.Solution;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Wave 18 (COMP-06): Application-aware RASP check callbacks (Debug, Tamper, Expiration,
/// ExpirationWarning via config or stripped [ObfyRaspCallback]) and opt-in shelf-life/expiration checks.
/// </summary>
public class Wave18RaspCallbacksAndShelfLifeTests : IDisposable
{
    private readonly string _tempDir;

    public Wave18RaspCallbacksAndShelfLifeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "obfy-wave18-rasp-" + Guid.NewGuid().ToString("N"));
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

    private static ObfuscationService CreateService()
    {
        var renamer = new SymbolRenamingObfuscator(new NameGenerator(), NullLogger<SymbolRenamingObfuscator>.Instance);
        IObfuscator[] obfuscators =
        [
            new StringEncryptionObfuscator(NullLogger<StringEncryptionObfuscator>.Instance),
            new ConstantEncryptionObfuscator(NullLogger<ConstantEncryptionObfuscator>.Instance),
            new ShelfLifeObfuscator(NullLogger<ShelfLifeObfuscator>.Instance),
            new AntiDebugObfuscator(NullLogger<AntiDebugObfuscator>.Instance),
            new AntiTamperObfuscator(NullLogger<AntiTamperObfuscator>.Instance),
            new ControlFlowObfuscator(NullLogger<ControlFlowObfuscator>.Instance),
            renamer,
            new MetadataRemovalObfuscator(NullLogger<MetadataRemovalObfuscator>.Instance)
        ];

        var pipeline = new ObfuscationPipeline(obfuscators, NullLogger<ObfuscationPipeline>.Instance);
        var assemblyProcessor = new AssemblyProcessor(NullLogger<AssemblyProcessor>.Instance);
        var sourceProcessor = new SourceProcessor(NullLogger<SourceProcessor>.Instance);
        var merger = new AssemblyMerger(NullLogger<AssemblyMerger>.Instance);
        var closedSet = new ClosedSetProcessor(NullLogger<ClosedSetProcessor>.Instance, pipeline, assemblyProcessor, renamer);
        return new ObfuscationService(
            assemblyProcessor,
            sourceProcessor,
            pipeline,
            merger,
            NullLogger<ObfuscationService>.Instance,
            closedSet);
    }

    private string CompileConsoleApp(string source, string name, bool referenceObfyAttributes = false)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Private.CoreLib.dll")),
            MetadataReference.CreateFromFile(typeof(System.IO.InvalidDataException).Assembly.Location)
        };
        if (referenceObfyAttributes)
        {
            refs.Add(MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "netstandard.dll")));
            refs.Add(MetadataReference.CreateFromFile(typeof(ObfyRaspCallbackAttribute).Assembly.Location));
        }

        var compilation = CSharpCompilation.Create(
            name,
            [syntaxTree],
            refs,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release));

        var dllPath = Path.Combine(_tempDir, $"{name}.dll");
        var emit = compilation.Emit(dllPath);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics));

        var runtimeConfigPath = Path.Combine(_tempDir, $"{name}.runtimeconfig.json");
        var tfm = $"net{Environment.Version.Major}.{Environment.Version.Minor}";
        var fwVer = $"{Environment.Version.Major}.{Environment.Version.Minor}.0";
        File.WriteAllText(runtimeConfigPath, $$"""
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
        return dllPath;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunDotnet(
        string dllPath,
        IDictionary<string, string?>? extraEnv = null)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\"")
        {
            WorkingDirectory = Path.GetDirectoryName(dllPath)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Isolate from any ambient profiler/startup-hook variables in the test runner environment.
        psi.Environment.Remove("CORECLR_ENABLE_PROFILING");
        psi.Environment.Remove("COR_ENABLE_PROFILING");
        psi.Environment.Remove("DOTNET_STARTUP_HOOKS");
        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
            {
                if (v is null)
                    psi.Environment.Remove(k);
                else
                    psi.Environment[k] = v;
            }
        }

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(30_000).ShouldBeTrue("Target process timed out.");
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    [Fact]
    public void RaspSettings_ParseValidateClonePresetAndGating_BehaveAsDocumented()
    {
        RaspSettings.TryParseExpirationDateUtc("2027-01-31", out var dateOnly).ShouldBeTrue();
        dateOnly.ShouldBe(new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc));

        RaspSettings.TryParseExpirationDateUtc("2027-01-31T12:30:00Z", out var exactUtc).ShouldBeTrue();
        exactUtc.ShouldBe(new DateTime(2027, 1, 31, 12, 30, 0, DateTimeKind.Utc));

        RaspSettings.TryParseExpirationDateUtc("not-a-date", out _).ShouldBeFalse();

        var invalid = new ObfySettings { Protection = { Rasp = { ExpirationDateUtc = "bad-date" } } };
        Should.Throw<ValidationException>(() => invalid.Validate());

        var valid = new ObfySettings
        {
            Level = ObfuscationLevel.Standard,
            Protection =
            {
                Rasp =
                {
                    DebugCallback = "Sec.OnDebug",
                    TamperCallback = "Sec.OnTamper",
                    ExpirationCallback = "Sec.OnExpire",
                    ExpirationWarningCallback = "Sec.OnWarn",
                    SuppressDefaultAction = true,
                    ExpirationDateUtc = "2028-06-01",
                    ExpirationWarningDays = 14,
                    CheckClockRollback = false
                }
            }
        };
        valid.Validate();
        ObfyConfigLoader.DiffersFromPreset(valid).ShouldBeTrue();

        var clone = valid.Clone();
        clone.Protection.Rasp.DebugCallback.ShouldBe("Sec.OnDebug");
        clone.Protection.Rasp.ExpirationDateUtc.ShouldBe("2028-06-01");
        clone.Protection.Rasp.ExpirationWarningDays.ShouldBe(14);
        clone.Protection.Rasp.SuppressDefaultAction.ShouldBeTrue();
        clone.Protection.Rasp.CheckClockRollback.ShouldBeFalse();
        clone.Protection.Rasp.DebugCallback = "Other.Changed";
        valid.Protection.Rasp.DebugCallback.ShouldBe("Sec.OnDebug");

        var warnings = new List<string>();
        var gated = new ObfySettings
        {
            Protection =
            {
                AntiDebug = false,
                AntiTamper = { Enabled = false },
                Rasp =
                {
                    DebugCallback = "Sec.OnDebug",
                    TamperCallback = "Sec.OnTamper",
                    ExpirationCallback = "Sec.OnExpire",
                    ExpirationWarningDays = 7
                }
            }
        };
        RuntimeProfileGating.Apply(gated, warnings);
        warnings.ShouldContain(w => w.Contains("debugCallback", StringComparison.OrdinalIgnoreCase));
        warnings.ShouldContain(w => w.Contains("tamperCallback", StringComparison.OrdinalIgnoreCase));
        warnings.ShouldContain(w => w.Contains("expirationDateUtc", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AntiDebug_RaspCallback_ViaConfigAndAttribute_InvokesHandlerAndControlsTermination()
    {
        const string source = """
            using System;
            using Obfy.Attributes;

            public static class SecurityHooks
            {
                private static int _count;

                [ObfyRaspCallback(ObfyRaspEvent.Debug)]
                public static bool OnDebug(int code)
                {
                    _count++;
                    Console.WriteLine($"ATTR_DEBUG={code}|COUNT={_count}");
                    return Environment.GetEnvironmentVariable("OBFY_TEST_ALLOW") == "1";
                }
            }

            public static class Program
            {
                public static int Work(int n)
                {
                    int acc = 0;
                    for (int i = 0; i < n; i++) acc += i;
                    return acc;
                }

                public static void Main()
                {
                    Console.WriteLine($"WORK={Work(5)}");
                }
            }
            """;

        var inputDll = CompileConsoleApp(source, "RaspDebugApp", referenceObfyAttributes: true);
        var outDir = Path.Combine(_tempDir, "out-debug");
        Directory.CreateDirectory(outDir);
        var outDll = Path.Combine(outDir, "RaspDebugApp.dll");
        File.Copy(Path.Combine(_tempDir, "RaspDebugApp.runtimeconfig.json"), Path.Combine(outDir, "RaspDebugApp.runtimeconfig.json"));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            ControlFlow = { Enabled = false },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Metadata = { RemoveDebugInfo = true, StripObfyAttributes = true },
            Protection = { AntiDebug = true }
        };

        var result = await CreateService().ObfuscateAsync(inputDll, outDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // [ObfyRaspCallback] and Obfy.Attributes assembly ref must be stripped cleanly.
        using (var mod = ModuleDefMD.Load(outDll))
        {
            mod.GetAssemblyRefs().Any(r => r.Name.String == "Obfy.Attributes").ShouldBeFalse();
        }

        // Clean run without debugger/profiler: callback does not fire.
        var clean = RunDotnet(outDll);
        clean.ExitCode.ShouldBe(0, clean.Stderr);
        clean.Stdout.ShouldContain("WORK=10");
        clean.Stdout.ShouldNotContain("ATTR_DEBUG=");

        // Trigger AntiDebug via CORECLR_ENABLE_PROFILING=1 with callback returning true (suppressed).
        var suppressed = RunDotnet(outDll, new Dictionary<string, string?>
        {
            ["CORECLR_ENABLE_PROFILING"] = "1",
            ["OBFY_TEST_ALLOW"] = "1"
        });
        suppressed.ExitCode.ShouldBe(0, suppressed.Stderr);
        suppressed.Stdout.ShouldContain("ATTR_DEBUG=1");
        suppressed.Stdout.ShouldContain("WORK=10");

        // Trigger AntiDebug with callback returning false (proceeds to default termination).
        var terminated = RunDotnet(outDll, new Dictionary<string, string?>
        {
            ["CORECLR_ENABLE_PROFILING"] = "1",
            ["OBFY_TEST_ALLOW"] = "0"
        });
        terminated.ExitCode.ShouldNotBe(0);
        terminated.Stdout.ShouldContain("ATTR_DEBUG=1");
    }

    [Fact]
    public async Task AntiTamper_RaspCallback_FiresOnTamperedPe_SuppressesOrPropagatesCustomException()
    {
        const string source = """
            using System;
            using System.IO;
            using Obfy.Attributes;

            public static class TamperHooks
            {
                [ObfyRaspCallback(ObfyRaspEvent.Tamper)]
                public static bool OnTamper(string reason)
                {
                    Console.WriteLine($"RASP_TAMPER={reason}");
                    if (Environment.GetEnvironmentVariable("OBFY_TEST_THROW") == "1")
                        throw new InvalidDataException("custom-tamper-exception");
                    return true;
                }
            }

            public static class Program
            {
                public static string Marker = "BENIGN_MARKER_PAYLOAD_1234567890";

                public static int Main()
                {
                    try
                    {
                        Console.WriteLine($"OK={Marker.Length}");
                        return 0;
                    }
                    catch (InvalidDataException ex)
                    {
                        Console.WriteLine($"CAUGHT={ex.Message}");
                        return 42;
                    }
                }
            }
            """;

        var inputDll = CompileConsoleApp(source, "RaspTamperApp", referenceObfyAttributes: true);
        var outDir = Path.Combine(_tempDir, "out-tamper");
        Directory.CreateDirectory(outDir);
        var outDll = Path.Combine(outDir, "RaspTamperApp.dll");
        File.Copy(Path.Combine(_tempDir, "RaspTamperApp.runtimeconfig.json"), Path.Combine(outDir, "RaspTamperApp.runtimeconfig.json"));

        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            ControlFlow = { Enabled = false },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Metadata = { RemoveDebugInfo = true, StripObfyAttributes = true },
            Protection =
            {
                AntiTamper =
                {
                    Enabled = true,
                    CheckEntryPoint = true,
                    CheckModuleInitializer = false
                }
            }
        };

        var result = await CreateService().ObfuscateAsync(inputDll, outDll, settings);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        // Untouched PE runs cleanly without triggering OnTamper.
        var clean = RunDotnet(outDll);
        clean.ExitCode.ShouldBe(0, clean.Stderr);
        clean.Stdout.ShouldContain("OK=32");
        clean.Stdout.ShouldNotContain("RASP_TAMPER=");

        // Flip 1 byte in the UTF-16 user string "BENIGN_MARKER_PAYLOAD_1234567890" on disk.
        var peBytes = File.ReadAllBytes(outDll);
        var needle = System.Text.Encoding.Unicode.GetBytes("BENIGN_MARKER_PAYLOAD");
        var idx = peBytes.AsSpan().IndexOf(needle);
        idx.ShouldBeGreaterThan(0);
        peBytes[idx] ^= 0x01;
        File.WriteAllBytes(outDll, peBytes);

        // Callback returns true -> suppresses FailFast and continues.
        var handled = RunDotnet(outDll);
        handled.ExitCode.ShouldBe(0, handled.Stderr);
        handled.Stdout.ShouldContain("RASP_TAMPER=tamper");
        handled.Stdout.ShouldContain("OK=32");

        // Callback throws InvalidDataException -> AntiTamper does NOT swallow it into FailFast;
        // the custom exception propagates cleanly out of Verify() (inserted before Main's body).
        var thrown = RunDotnet(outDll, new Dictionary<string, string?> { ["OBFY_TEST_THROW"] = "1" });
        thrown.ExitCode.ShouldNotBe(0);
        thrown.Stdout.ShouldContain("RASP_TAMPER=tamper");
        thrown.Stderr.ShouldContain("InvalidDataException: custom-tamper-exception");
        thrown.Stderr.ShouldNotContain("Obfy anti-tamper");
    }

    [Fact]
    public async Task ShelfLife_ExpiredAssembly_BlocksByDefault_AndHonorsRaspCallbackSuppression()
    {
        const string source = """
            using System;

            public static class ExpHooks
            {
                public static void OnExpired(string reason)
                {
                    Console.WriteLine($"RASP_EXPIRED={reason}");
                }
            }

            public static class Program
            {
                public static int Compute(int x)
                {
                    int s = 0;
                    for (int i = 0; i < x; i++) s += i * 2;
                    return s;
                }

                public static void Main()
                {
                    Console.WriteLine($"RESULT={Compute(4)}");
                }
            }
            """;

        var inputDll = CompileConsoleApp(source, "ShelfLifeExpiredApp");

        // 1. Expired without callback -> throws InvalidOperationException; zero raw expiry ticks in IL.
        var outDir1 = Path.Combine(_tempDir, "out-exp-default");
        Directory.CreateDirectory(outDir1);
        var outDll1 = Path.Combine(outDir1, "ShelfLifeExpiredApp.dll");
        File.Copy(Path.Combine(_tempDir, "ShelfLifeExpiredApp.runtimeconfig.json"), Path.Combine(outDir1, "ShelfLifeExpiredApp.runtimeconfig.json"));

        var expiredTicks = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var res1 = await CreateService().ObfuscateAsync(inputDll, outDll1, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            ControlFlow = { Enabled = false },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Protection =
            {
                Rasp =
                {
                    ExpirationDateUtc = "2020-01-01",
                    CheckClockRollback = false
                }
            }
        });
        res1.Success.ShouldBeTrue(res1.ErrorMessage);

        using (var mod = ModuleDefMD.Load(outDll1))
        {
            // Verify raw expiration ticks constant does not appear anywhere in IL (must be XOR-split).
            var hasRawTicks = mod.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Any(i => i.OpCode == OpCodes.Ldc_I8 && i.Operand is long v && v == expiredTicks);
            hasRawTicks.ShouldBeFalse("Expiration timestamp must be XOR-split, never stored as a raw ldc.i8.");
        }

        var run1 = RunDotnet(outDll1);
        run1.ExitCode.ShouldNotBe(0);
        run1.Stderr.ShouldContain("InvalidOperationException");
        run1.Stderr.ShouldContain("evaluation period has expired");
        run1.Stderr.ShouldNotContain("Obfy");

        // 2. Expired WITH void(string) callback + SuppressDefaultAction=true -> runs callback and continues.
        var outDir2 = Path.Combine(_tempDir, "out-exp-suppressed");
        Directory.CreateDirectory(outDir2);
        var outDll2 = Path.Combine(outDir2, "ShelfLifeExpiredApp.dll");
        File.Copy(Path.Combine(_tempDir, "ShelfLifeExpiredApp.runtimeconfig.json"), Path.Combine(outDir2, "ShelfLifeExpiredApp.runtimeconfig.json"));

        var res2 = await CreateService().ObfuscateAsync(inputDll, outDll2, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            ControlFlow = { Enabled = false },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Protection =
            {
                Rasp =
                {
                    ExpirationDateUtc = "2020-01-01",
                    ExpirationCallback = "ExpHooks.OnExpired",
                    SuppressDefaultAction = true,
                    CheckClockRollback = false
                }
            }
        });
        res2.Success.ShouldBeTrue(res2.ErrorMessage);

        var run2 = RunDotnet(outDll2);
        run2.ExitCode.ShouldBe(0, run2.Stderr);
        run2.Stdout.ShouldContain("RASP_EXPIRED=expired");
        run2.Stdout.ShouldContain("RESULT=12");
    }

    [Theory]
    [InlineData(RuntimeProfile.Default)]
    [InlineData(RuntimeProfile.NativeAot)]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task ShelfLife_FutureDateAndWarningWindow_RunsCleanlyAcrossAllProfiles(RuntimeProfile profile)
    {
        const string source = """
            using System;

            public static class WarnHooks
            {
                private static int _warnCount;
                public static void OnWarn(int daysRemaining)
                {
                    _warnCount++;
                    Console.WriteLine($"WARN_DAYS={daysRemaining}|WARN_COUNT={_warnCount}");
                }
            }

            public static class Program
            {
                public static int Step(int n)
                {
                    int total = 0;
                    for (int i = 0; i < n; i++) total += i;
                    return total;
                }

                public static void Main()
                {
                    Console.WriteLine($"SUM={Step(6) + Step(4)}");
                }
            }
            """;

        var inputDll = CompileConsoleApp(source, $"ShelfLifeWarn_{profile}");
        var outDir = Path.Combine(_tempDir, $"out-warn-{profile}");
        Directory.CreateDirectory(outDir);
        var outDll = Path.Combine(outDir, $"ShelfLifeWarn_{profile}.dll");
        File.Copy(
            Path.Combine(_tempDir, $"ShelfLifeWarn_{profile}.runtimeconfig.json"),
            Path.Combine(outDir, $"ShelfLifeWarn_{profile}.runtimeconfig.json"));

        var expiresIn5Days = DateTime.UtcNow.AddDays(5).AddHours(12).ToString("O");
        var res = await CreateService().ObfuscateAsync(inputDll, outDll, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            RuntimeProfile = profile,
            StringEncryption = { Enabled = false },
            ControlFlow = { Enabled = false },
            SymbolRenaming = { Enabled = true, PreservePublicApi = false },
            Protection =
            {
                Rasp =
                {
                    ExpirationDateUtc = expiresIn5Days,
                    ExpirationWarningDays = 10,
                    ExpirationWarningCallback = "WarnHooks.OnWarn",
                    CheckClockRollback = true
                }
            }
        });
        res.Success.ShouldBeTrue(res.ErrorMessage);

        var run = RunDotnet(outDll);
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldContain("SUM=21");
        run.Stdout.ShouldContain("WARN_DAYS=5|WARN_COUNT=1");
        // Warning must fire at most once even though Main + Step + .cctor all invoke Check().
        run.Stdout.ShouldNotContain("WARN_COUNT=2");
    }

    [Fact]
    public async Task RaspCallback_MissingOrInvalidSignature_EmitsWarningAndFallsBackCleanly()
    {
        const string source = """
            using System;

            public class BadHooks
            {
                public void InstanceMethod() { }
                public static int WrongReturnType() => 1;
            }

            public static class Program
            {
                public static void Main() => Console.WriteLine("OK");
            }
            """;

        var inputDll = CompileConsoleApp(source, "BadRaspApp");
        var outDll = Path.Combine(_tempDir, "BadRaspApp.obf.dll");

        var res = await CreateService().ObfuscateAsync(inputDll, outDll, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = false },
            ControlFlow = { Enabled = false },
            SymbolRenaming = { Enabled = false },
            Protection =
            {
                AntiDebug = true,
                Rasp =
                {
                    DebugCallback = "MissingType.Nope",
                    ExpirationDateUtc = "2099-01-01",
                    ExpirationCallback = "BadHooks.InstanceMethod"
                }
            }
        });

        res.Success.ShouldBeTrue(res.ErrorMessage);
        res.Warnings.ShouldContain(w => w.Contains("MissingType.Nope", StringComparison.Ordinal));
        res.Warnings.ShouldContain(w => w.Contains("unsupported signature", StringComparison.OrdinalIgnoreCase));
    }
}
