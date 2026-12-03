using System.Text.Json;
using Autofac;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.Core.DependencyInjection;
using Obfy.Core.Models;
using Obfy.Core.Services;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Packing is all-or-nothing and only for payloads the packed host can run: a failure restores the
/// managed PE, an unsupported target framework is refused before any file changes, the original
/// runtimeconfig (frameworks, configProperties) is kept, the portable launcher's runtimeconfig follows
/// the payload, and a void Main's <c>Environment.ExitCode</c> survives the launcher.
/// </summary>
public class PackingTargetTests
{
    private static string NewDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-packtarget-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, true); } catch { /* ignore */ }
    }

    private static string CompileExe(string source, string dir, string name, params string[] referencePaths)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
        foreach (var referencePath in referencePaths)
            references = references.Append(MetadataReference.CreateFromFile(referencePath));
        var compilation = CSharpCompilation.Create(
            name, new[] { tree }, references, new CSharpCompilationOptions(OutputKind.ConsoleApplication));
        var path = Path.Combine(dir, name + ".exe");
        var emit = compilation.Emit(path);
        emit.Success.ShouldBeTrue(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    private static string CompileLibrary(string source, string dir, string name)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(
            name, new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(dir, name + ".dll");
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

    private static string AppSource(string targetFramework) => $$"""
        [assembly: System.Runtime.Versioning.TargetFramework("{{targetFramework}}")]
        public static class Program { public static int Main() => 11; }
        """;

    private static ObfySettings NativeSettings() => new()
    {
        Level = ObfuscationLevel.Custom,
        Packing = { Enabled = true }
    };

    private static ObfySettings PortableSettings() => new()
    {
        Level = ObfuscationLevel.Custom,
        Packing = { Enabled = true, Rid = "portable" }
    };

    private static string[] Leftovers(string dir, params string[] expected)
    {
        var keep = expected.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.GetFileSystemEntries(dir).Where(f => !keep.Contains(Path.GetFullPath(f))).ToArray();
    }

    // ---- NativePacker is transactional ---------------------------------------------------------

    [Fact]
    public void NativePack_RuntimeConfigCannotBePublished_RestoresTheManagedPe()
    {
        var dir = NewDir("txn");
        try
        {
            var input = CompileExe(AppSource(".NETCoreApp,Version=v8.0"), dir, "TxnApp");
            var output = Path.Combine(dir, "TxnApp.obf.exe");
            File.Copy(input, output);
            var original = File.ReadAllBytes(output);

            // A directory squatting on the runtimeconfig path makes the second step of the swap fail.
            var runtimeConfig = NativePacker.RuntimeConfigPathFor(output);
            Directory.CreateDirectory(runtimeConfig);

            var ex = Should.Throw<InvalidOperationException>(() => NativePacker.Pack(output, NativeSettings(), input));
            ex.Message.ShouldContain("restored");

            File.ReadAllBytes(output).ShouldBe(original, "the output must still be the runnable managed PE");
            Leftovers(dir, input, output, runtimeConfig).ShouldBeEmpty();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public void NativePack_RuntimeConfigCannotBePublished_KeepsAnExistingRuntimeConfig()
    {
        var dir = NewDir("txn-cfg");
        try
        {
            var input = CompileExe(AppSource(".NETCoreApp,Version=v8.0"), dir, "TxnCfgApp");
            var output = Path.Combine(dir, "TxnCfgApp.obf.exe");
            File.Copy(input, output);
            var original = File.ReadAllBytes(output);

            // A read-only existing runtimeconfig cannot be replaced; the swap must roll back.
            var runtimeConfig = NativePacker.RuntimeConfigPathFor(output);
            File.WriteAllText(runtimeConfig, """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}""");
            var before = File.ReadAllText(runtimeConfig);
            File.SetAttributes(runtimeConfig, FileAttributes.ReadOnly);
            try
            {
                Should.Throw<InvalidOperationException>(() => NativePacker.Pack(output, NativeSettings(), input));

                File.ReadAllBytes(output).ShouldBe(original);
                File.ReadAllText(runtimeConfig).ShouldBe(before);
            }
            finally
            {
                File.SetAttributes(runtimeConfig, FileAttributes.Normal);
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- NativePacker refuses payloads the host cannot run ------------------------------------

    [Theory]
    [InlineData(".NETFramework,Version=v4.8")]
    [InlineData(".NETCoreApp,Version=v6.0")]
    [InlineData(".NETCoreApp,Version=v7.0")]
    public void NativePack_UnsupportedTarget_FailsBeforeTouchingAnything(string targetFramework)
    {
        var dir = NewDir("reject");
        try
        {
            var input = CompileExe(AppSource(targetFramework), dir, "RejectApp");
            var output = Path.Combine(dir, "RejectApp.obf.exe");
            File.Copy(input, output);
            var original = File.ReadAllBytes(output);

            var ex = Should.Throw<InvalidOperationException>(() => NativePacker.Pack(output, NativeSettings(), input));
            ex.Message.ShouldContain("portable");

            File.ReadAllBytes(output).ShouldBe(original);
            File.Exists(NativePacker.RuntimeConfigPathFor(output)).ShouldBeFalse();
            Leftovers(dir, input, output).ShouldBeEmpty();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void NativePack_NetFrameworkRuntimeConfigMoniker_IsNotReadAsMajor48()
    {
        var dir = NewDir("net48json");
        try
        {
            var input = CompileExe("public static class Program { public static int Main() => 11; }", dir, "Net48Json");
            var stripped = Path.Combine(dir, "Stripped.exe");
            using (var module = dnlib.DotNet.ModuleDefMD.Load(input))
            {
                var assembly = module.Assembly!;
                for (var i = assembly.CustomAttributes.Count - 1; i >= 0; i--)
                {
                    if (assembly.CustomAttributes[i].TypeFullName == "System.Runtime.Versioning.TargetFrameworkAttribute")
                        assembly.CustomAttributes.RemoveAt(i);
                }

                foreach (var reference in module.GetAssemblyRefs())
                    reference.Version = new Version(0, 0, 0, 0);
                module.Write(stripped);
            }

            File.WriteAllText(Path.ChangeExtension(stripped, ".runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net48"}}""");

            // "net48" carries no major version; with nothing else to go on the target is unknown.
            Should.Throw<InvalidOperationException>(() =>
                NativePacker.ResolveTfmMajor(File.ReadAllBytes(stripped), stripped));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- NativePacker keeps the original runtimeconfig ----------------------------------------

    [Fact]
    public void NativePack_KeepsFrameworksAndConfigPropertiesFromTheInputRuntimeConfig()
    {
        var dir = NewDir("keepcfg");
        try
        {
            var input = CompileExe(AppSource(".NETCoreApp,Version=v8.0"), dir, "KeepCfgApp");
            File.WriteAllText(Path.ChangeExtension(input, ".runtimeconfig.json"), """
                {
                  "runtimeOptions": {
                    "tfm": "net8.0",
                    "frameworks": [
                      { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
                      { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.0" }
                    ],
                    "configProperties": {
                      "System.Runtime.TieredPGO": true,
                      "System.GC.Server": true
                    }
                  }
                }
                """);
            var output = Path.Combine(dir, "KeepCfgApp.obf.exe");
            File.Copy(input, output);

            NativePacker.Pack(output, NativeSettings(), input);

            using var doc = JsonDocument.Parse(File.ReadAllText(NativePacker.RuntimeConfigPathFor(output)));
            var options = doc.RootElement.GetProperty("runtimeOptions");
            options.GetProperty("tfm").GetString().ShouldBe("net8.0");
            var names = options.GetProperty("frameworks").EnumerateArray()
                .Select(f => f.GetProperty("name").GetString()).ToArray();
            names.ShouldBe(new[] { "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App" });
            options.GetProperty("configProperties").GetProperty("System.GC.Server").GetBoolean().ShouldBeTrue();
            options.GetProperty("configProperties").GetProperty("System.Runtime.TieredPGO").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- ManagedLauncherPacker follows the payload --------------------------------------------

    private static string PackPortable(string dir, string targetFramework, string name)
    {
        var input = CompileExe(AppSource(targetFramework), dir, name);
        var output = Path.Combine(dir, name + ".obf.exe");
        File.Copy(input, output);
        var warnings = new List<string>();
        PackingApplicator.Pack(output, PortableSettings(), input, warnings);
        return File.ReadAllText(ManagedLauncherPacker.RuntimeConfigPathFor(output));
    }

    [Fact]
    public void PortablePack_PayloadNewerThanTheObfyRuntime_TargetsThePayloadRuntime()
    {
        var dir = NewDir("portable-newer");
        try
        {
            var json = PackPortable(dir, ".NETCoreApp,Version=v99.0", "NewerApp");
            json.ShouldContain("\"tfm\": \"net99.0\"");
            json.ShouldContain("\"version\": \"99.0.0\"");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void PortablePack_PayloadOlderThanTheObfyRuntime_KeepsTheRuntimeTheLauncherWasCompiledAgainst()
    {
        var dir = NewDir("portable-older");
        try
        {
            var json = PackPortable(dir, ".NETCoreApp,Version=v8.0", "OlderApp");
            var host = Environment.Version.Major;
            json.ShouldContain($"\"tfm\": \"net{host}.0\"");
            json.ShouldContain($"\"version\": \"{host}.0.0\"");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void PortablePack_KeepsDesktopFrameworkAndRaisesItToTheLauncherRuntime()
    {
        var dir = NewDir("portable-desktop");
        try
        {
            var input = CompileExe(AppSource(".NETCoreApp,Version=v8.0"), dir, "DesktopApp");
            File.WriteAllText(Path.ChangeExtension(input, ".runtimeconfig.json"), """
                {
                  "runtimeOptions": {
                    "tfm": "net8.0",
                    "frameworks": [
                      { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
                      { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.0" }
                    ],
                    "configProperties": { "System.GC.Server": true }
                  }
                }
                """);
            var output = Path.Combine(dir, "DesktopApp.obf.exe");
            File.Copy(input, output);
            PackingApplicator.Pack(output, PortableSettings(), input, new List<string>());

            using var doc = JsonDocument.Parse(File.ReadAllText(ManagedLauncherPacker.RuntimeConfigPathFor(output)));
            var options = doc.RootElement.GetProperty("runtimeOptions");
            var host = Environment.Version.Major;
            options.GetProperty("tfm").GetString().ShouldBe($"net{host}.0");
            foreach (var framework in options.GetProperty("frameworks").EnumerateArray())
                framework.GetProperty("version").GetString().ShouldBe($"{host}.0.0");
            options.GetProperty("frameworks").EnumerateArray()
                .Select(f => f.GetProperty("name").GetString())
                .ShouldContain("Microsoft.WindowsDesktop.App");
            options.GetProperty("configProperties").GetProperty("System.GC.Server").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void PortablePack_VoidMainEnvironmentExitCode_IsTheLauncherExitCode()
    {
        var dir = NewDir("portable-exitcode");
        try
        {
            const string source = "public static class Program { public static void Main() { System.Environment.ExitCode = 9; } }";
            var input = CompileExe(source, dir, "ExitCodeApp");
            var output = Path.Combine(dir, "ExitCodeApp.obf.exe");
            File.Copy(input, output);
            PackingApplicator.Pack(output, PortableSettings(), input, new List<string>());

            var launcher = ManagedLauncherPacker.LauncherPathFor(output);
            var start = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{launcher}\"")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            using var process = System.Diagnostics.Process.Start(start)!;
            var stderr = process.StandardError.ReadToEnd();
            process.StandardOutput.ReadToEnd();
            process.WaitForExit(30000).ShouldBeTrue("launcher timed out");
            process.ExitCode.ShouldBe(9, stderr);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- H3: Transactional single-file packing -------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleFile_InPlacePackingFailure_LibraryWithoutEntryPoint_LeavesOriginalInputUntouched(bool portable)
    {
        var dir = NewDir("inplace-lib-fail");
        try
        {
            var input = CompileLibrary(
                "public static class Lib { public static string S() => \"secret-literal\"; }",
                dir,
                "InPlaceLib");
            var originalBytes = await File.ReadAllBytesAsync(input);
            var settings = portable ? PortableSettings() : NativeSettings();
            settings.StringEncryption.Enabled = true;

            var result = await CreateService().ObfuscateAsync(input, input, settings);

            result.Success.ShouldBeFalse();
            result.ErrorMessage!.ShouldContain("Packing failed");
            result.ErrorMessage!.ShouldContain("entry point");
            (await File.ReadAllBytesAsync(input)).ShouldBe(originalBytes);
            Leftovers(dir, input).ShouldBeEmpty();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SingleFile_InPlacePackingFailure_UnsupportedTfm_LeavesOriginalInputUntouched()
    {
        var dir = NewDir("inplace-tfm-fail");
        try
        {
            var input = CompileExe(AppSource(".NETCoreApp,Version=v6.0"), dir, "LegacyApp");
            var originalBytes = await File.ReadAllBytesAsync(input);
            var settings = NativeSettings();
            settings.StringEncryption.Enabled = true;

            var result = await CreateService().ObfuscateAsync(input, input, settings);

            result.Success.ShouldBeFalse();
            result.ErrorMessage!.ShouldContain("Packing failed");
            (await File.ReadAllBytesAsync(input)).ShouldBe(originalBytes);
            Leftovers(dir, input).ShouldBeEmpty();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SingleFile_PackingFailure_PreservesPreExistingOutputAndIncrementalCache()
    {
        var dir = NewDir("pack-fail-cache");
        try
        {
            var input = CompileLibrary(
                "public static class Lib { public static string S() => \"secret-literal\"; }",
                dir,
                "Lib");
            var output = Path.Combine(dir, "Lib.obf.dll");
            var service = CreateService();

            var noPackSettings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                StringEncryption = { Enabled = true },
                Incremental = { Enabled = true }
            };
            var baseline = await service.ObfuscateAsync(input, output, noPackSettings);
            baseline.Success.ShouldBeTrue(baseline.ErrorMessage);
            var priorOutputBytes = await File.ReadAllBytesAsync(output);
            var cachePath = IncrementalCache.CachePath(output);
            File.Exists(cachePath).ShouldBeTrue();
            var priorCacheBytes = await File.ReadAllBytesAsync(cachePath);

            var packSettings = NativeSettings();
            packSettings.StringEncryption.Enabled = true;
            packSettings.Incremental.Enabled = true;

            var failed = await service.ObfuscateAsync(input, output, packSettings);
            failed.Success.ShouldBeFalse();
            failed.ErrorMessage!.ShouldContain("Packing failed");
            (await File.ReadAllBytesAsync(output)).ShouldBe(priorOutputBytes);
            (await File.ReadAllBytesAsync(cachePath)).ShouldBe(priorCacheBytes);

            // Previous valid cache still hits when packing is disabled again.
            var hit = await service.ObfuscateAsync(input, output, noPackSettings);
            hit.Success.ShouldBeTrue(hit.ErrorMessage);
            hit.FromCache.ShouldBeTrue();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    [Trait("Category", "WindowsOnly")]
    public async Task SingleFile_InPlacePackingCommitFailure_RestoresOriginalExeAndRuntimeConfig()
    {
        var dir = NewDir("pack-commit-fail");
        try
        {
            var input = CompileExe(AppSource(".NETCoreApp,Version=v8.0"), dir, "CommitApp");
            var runtimeConfig = NativePacker.RuntimeConfigPathFor(input);
            const string originalConfig = """{"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}""";
            await File.WriteAllTextAsync(runtimeConfig, originalConfig);
            var originalBytes = await File.ReadAllBytesAsync(input);

            File.SetAttributes(runtimeConfig, FileAttributes.ReadOnly);
            try
            {
                var settings = NativeSettings();
                settings.StringEncryption.Enabled = true;

                var result = await CreateService().ObfuscateAsync(input, input, settings);

                result.Success.ShouldBeFalse();
                result.ErrorMessage!.ShouldContain("Failed to save output");
                (await File.ReadAllBytesAsync(input)).ShouldBe(originalBytes);
                (await File.ReadAllTextAsync(runtimeConfig)).ShouldBe(originalConfig);
            }
            finally
            {
                File.SetAttributes(runtimeConfig, FileAttributes.Normal);
            }

            Leftovers(dir, input, runtimeConfig).ShouldBeEmpty();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- H2: MergeAndObfuscateAsync .runtimeconfig.json preservation & single gating ------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeAndObfuscate_WithPacking_PreservesPrimaryRuntimeConfigAndConfigProperties(bool portable)
    {
        var dir = NewDir("merge-pack-cfg");
        try
        {
            var inDir = Path.Combine(dir, "in");
            var outDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(outDir);

            var lib = CompileLibrary(
                "public static class Helper { public static int Add(int a, int b) => a + b; }",
                inDir,
                "MergeLib");
            var app = CompileExe(
                """
                [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
                public static class Program { public static int Main() => Helper.Add(19, 23); }
                """,
                inDir,
                "MergeApp",
                lib);

            await File.WriteAllTextAsync(Path.ChangeExtension(app, ".runtimeconfig.json"), """
                {
                  "runtimeOptions": {
                    "tfm": "net8.0",
                    "frameworks": [
                      { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
                      { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.0" }
                    ],
                    "configProperties": {
                      "System.GC.Server": true,
                      "Custom.Switch": "enabled"
                    }
                  }
                }
                """);

            var output = Path.Combine(outDir, "Combined.exe");
            var settings = portable ? PortableSettings() : NativeSettings();
            settings.StringEncryption.Enabled = true;

            var result = await CreateService().MergeAndObfuscateAsync([app, lib], output, settings);
            result.Success.ShouldBeTrue(result.ErrorMessage);

            var outRuntimeConfig = portable
                ? ManagedLauncherPacker.RuntimeConfigPathFor(output)
                : NativePacker.RuntimeConfigPathFor(output);
            File.Exists(outRuntimeConfig).ShouldBeTrue();

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(outRuntimeConfig));
            var options = doc.RootElement.GetProperty("runtimeOptions");
            var frameworks = options.GetProperty("frameworks").EnumerateArray()
                .Select(f => f.GetProperty("name").GetString()).ToArray();
            frameworks.ShouldContain("Microsoft.NETCore.App");
            frameworks.ShouldContain("Microsoft.WindowsDesktop.App");
            options.GetProperty("configProperties").GetProperty("System.GC.Server").GetBoolean().ShouldBeTrue();
            options.GetProperty("configProperties").GetProperty("Custom.Switch").GetString().ShouldBe("enabled");

            if (portable)
            {
                var launcher = ManagedLauncherPacker.LauncherPathFor(output);
                var start = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{launcher}\"")
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                };
                using var proc = System.Diagnostics.Process.Start(start)!;
                var stderr = await proc.StandardError.ReadToEndAsync();
                await proc.StandardOutput.ReadToEndAsync();
                proc.WaitForExit(30000).ShouldBeTrue("portable launcher timed out");
                proc.ExitCode.ShouldBe(42, stderr);
            }
            else if (OperatingSystem.IsWindows())
            {
                var start = new System.Diagnostics.ProcessStartInfo(output)
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                };
                using var proc = System.Diagnostics.Process.Start(start)!;
                var stderr = await proc.StandardError.ReadToEndAsync();
                await proc.StandardOutput.ReadToEndAsync();
                proc.WaitForExit(30000).ShouldBeTrue("native packed host timed out");
                proc.ExitCode.ShouldBe(42, stderr);
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task MergeAndObfuscate_WithRuntimeGating_EmitsGatingWarningOnce()
    {
        var dir = NewDir("merge-single-gate");
        try
        {
            var lib = CompileLibrary("public static class A { public static int One() => 1; }", dir, "LibA");
            var app = CompileExe(
                "public static class Program { public static int Main() => A.One(); }",
                dir,
                "AppB",
                lib);
            var output = Path.Combine(dir, "Merged.exe");

            var settings = new ObfySettings
            {
                Level = ObfuscationLevel.Custom,
                RuntimeProfile = RuntimeProfile.NativeAot,
                StringEncryption = { Enabled = true },
                Protection = { AntiTamper = { Enabled = true } }
            };

            var result = await CreateService().MergeAndObfuscateAsync([app, lib], output, settings);

            result.Success.ShouldBeTrue(result.ErrorMessage);
            result.Warnings.Count(w => w.Contains("Anti-tamper disabled for NativeAOT", StringComparison.Ordinal))
                .ShouldBe(1);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task MergeAndObfuscate_NativePackedDllWithIncremental_TracksExactPackingWarningsInCache()
    {
        var dir = NewDir("merge-pack-cache-warn");
        try
        {
            var inDir = Path.Combine(dir, "in");
            var outDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(outDir);

            var lib = CompileLibrary("public static class Helper { public static int V() => 7; }", inDir, "Lib");
            var app = CompileExe(
                """
                [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
                public static class Program { public static int Main() => Helper.V(); }
                """,
                inDir,
                "App",
                lib);
            var output = Path.Combine(outDir, "Merged.dll");

            var settings = NativeSettings();
            settings.Incremental.Enabled = true;

            var service = CreateService();
            var first = await service.MergeAndObfuscateAsync([app, lib], output, settings);
            first.Success.ShouldBeTrue(first.ErrorMessage);
            first.Warnings.ShouldContain(PackingApplicator.DllExtensionWarning);

            using (var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(IncrementalCache.CachePath(output))))
                doc.RootElement.GetProperty("warnings").GetInt32().ShouldBe(0);

            var second = await service.MergeAndObfuscateAsync([app, lib], output, settings);
            second.Success.ShouldBeTrue(second.ErrorMessage);
            second.FromCache.ShouldBeTrue();
            second.Warnings.ShouldContain(PackingApplicator.DllExtensionWarning);
            second.Warnings.ShouldNotContain(w => w.StartsWith("The run that produced this output raised", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
